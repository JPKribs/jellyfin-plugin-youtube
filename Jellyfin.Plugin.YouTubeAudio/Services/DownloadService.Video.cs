using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeAudio.Models;
using Jellyfin.Plugin.YouTubeAudio.Services.Videos;
using Jellyfin.Plugin.YouTubeAudio.Utilities;
using Siphonophore.Stolon;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using YoutubeDLSharp.Metadata;
using YoutubeDLSharp.Options;

namespace Jellyfin.Plugin.YouTubeAudio.Services;

/// <content>
/// Queueing and downloading videos. They share the queue, the download lock and the yt-dlp copy with songs.
/// </content>
public sealed partial class DownloadService
{
    // Makes yt-dlp pass over a live stream, which would hold the queue until it ends, if it ever does.
    private const string NotLiveFilter = "!is_live";

    // yt-dlp's exit code when a --break-match-filters filter passed over a video. It prints nothing about it while --print is used.
    private const int FilteredExitCode = 101;

    // yt-dlp prints this with the final path once a video is downloaded, merged and moved into place.
    private const string OutputFileMarker = "outfile: ";

    // How yt-dlp's warning about a subtitle it could not download starts.
    private const string SubtitleWarning = "Unable to download video subtitles";

    /// <summary>What replaces the extension in the file name of a cached video's poster.</summary>
    internal const string PosterExtension = ".poster.jpeg";

    // A frame from a large video on a slow disk or processor.
    private static readonly TimeSpan _posterTimeout = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, int> _progress = new(StringComparer.Ordinal);
    private readonly object _videoQueueLock = new();

    /// <summary>
    /// Gets or sets what runs after each song or video is downloaded, before the next one starts.
    /// </summary>
    internal Func<QueueItem, Task>? Downloaded { get; set; }

    /// <summary>
    /// Queues a YouTube link for download as video. A playlist or channel link queues each of its videos. A video whose
    /// name is taken is left out: in the queue always, and in the library unless Settings replaces duplicates.
    /// </summary>
    /// <param name="url">The YouTube link.</param>
    /// <param name="options">The quality and file type, or null for the ones in Settings.</param>
    /// <param name="title">The title for a single video, or null to use YouTube's.</param>
    /// <param name="maxPlaylistItems">The most videos a playlist may have, or 0 for no limit.</param>
    /// <param name="cancellationToken">Cancels reading the link (tied to the HTTP request).</param>
    /// <returns>The created queue items, and how many videos were left out.</returns>
    /// <exception cref="ArgumentException">Video is off, the link is not a YouTube link, its playlist could not be read or is over the limit, or a single video's name is taken.</exception>
    public async Task<QueueResult> QueueVideosAsync(string url, VideoOptions? options, string? title, int maxPlaylistItems = 0, CancellationToken cancellationToken = default)
    {
        RequireKind(MediaKind.Video);
        if (string.IsNullOrWhiteSpace(url))
        {
            throw UserMessages.Argument(TranslationKeys.MessageEnterYouTubeUrl);
        }

        if (!TryNormalizeYouTubeUrl(url, out var normalizedUrl))
        {
            throw UserMessages.Argument(TranslationKeys.ErrorNotYouTubeUrl);
        }

        // A link to one video is that video, even when it also names the playlist it was opened from.
        if (!IsSingleVideoUrl(normalizedUrl))
        {
            var playlist = await ReadPlaylistAsync(normalizedUrl, maxPlaylistItems, cancellationToken).ConfigureAwait(false);
            if (playlist is { Videos.Count: > 0 })
            {
                if (maxPlaylistItems > 0 && playlist.Listed > maxPlaylistItems)
                {
                    throw UserMessages.Mark(
                        new PlaylistTooLargeException(StolonTranslations.Format(TranslationKeys.ErrorPlaylistTooLarge, null, maxPlaylistItems)),
                        TranslationKeys.ErrorPlaylistTooLarge,
                        maxPlaylistItems);
                }

                return QueueListedVideos(playlist.Videos, playlist.Title, options);
            }

            throw UserMessages.Argument(TranslationKeys.ErrorPlaylistUnavailable);
        }

        // The name decides whether the video is a duplicate, so YouTube is asked for it now. Without an answer the
        // download itself says what is wrong, and importing checks the name again.
        var hasTitle = !string.IsNullOrWhiteSpace(title);
        var name = hasTitle ? title : await ReadTitleAsync(normalizedUrl, cancellationToken).ConfigureAwait(false);
        var item = CreateVideoItem(normalizedUrl, name, hasTitle, new VideoInfo { Options = VideoFormatOptions.Normalize(options ?? VideoFormatOptions.FromConfig(Config)) });
        var result = AddVideos([item]);
        if (result.Items.Count == 0)
        {
            throw UserMessages.Argument(TranslationKeys.ErrorVideoNameTaken, VideoName.Get(name, null));
        }

        return result;
    }

    /// <summary>
    /// Queues videos of a playlist for download as video.
    /// </summary>
    /// <param name="videos">The videos.</param>
    /// <param name="playlist">The playlist's name, or null.</param>
    /// <param name="options">The quality and file type, or null for the ones in Settings.</param>
    /// <returns>The created queue items, and how many videos were left out.</returns>
    internal QueueResult QueueListedVideos(IReadOnlyList<ListedVideo> videos, string? playlist, VideoOptions? options = null)
    {
        var normalized = VideoFormatOptions.Normalize(options ?? VideoFormatOptions.FromConfig(Config));
        return AddVideos(videos.Select(video => CreateVideoItem(video.Url, video.Title, false, new VideoInfo
        {
            Options = normalized,
            VideoId = video.Id,
            Channel = video.Channel,
            Playlist = playlist
        })).ToList());
    }

    /// <summary>
    /// Queues videos of a playlist for download as audio.
    /// </summary>
    /// <param name="videos">The videos.</param>
    /// <returns>The created queue items.</returns>
    internal QueueResult QueueListedSongs(IReadOnlyList<ListedVideo> videos)
    {
        var extension = Config.AudioFormat.ToFileExtension();
        var now = UtcTime.Format(DateTime.UtcNow);
        var result = new QueueResult();
        foreach (var video in videos)
        {
            var item = CreateSingleQueueItem(video.Url, extension, now, null, null, null, null);
            item.Title = string.IsNullOrWhiteSpace(video.Title) ? null : CleanYouTubeTitle(video.Title, null);
            _dbProvider.Database.AddItem(item);
            result.Items.Add(item.ToDto());
        }

        return result;
    }

    // Adds the videos whose names are free. The lock keeps two requests from both taking a name.
    private QueueResult AddVideos(IReadOnlyList<QueueItem> items)
    {
        lock (_videoQueueLock)
        {
            var taken = GetQueuedVideoNames();
            var folders = GetLibraryFolders();
            var result = new QueueResult();
            foreach (var item in items)
            {
                var name = item.Title == null ? null : VideoName.Get(item.Title, item.Video?.VideoId);
                if (name != null && (IsInLibrary(folders, name) || !taken.Add(name)))
                {
                    result.Duplicates++;
                    continue;
                }

                _dbProvider.Database.AddItem(item);
                result.Items.Add(item.ToDto());
            }

            _logger.LogDebug("Queued {Count} video(s) and left out {Duplicates}", result.Items.Count, result.Duplicates);
            return result;
        }
    }

    // The names of the videos already in the queue, which a new one may not have.
    private HashSet<string> GetQueuedVideoNames()
        => _dbProvider.Database.GetAllItems()
            .Where(item => item is { Kind: MediaKind.Video, Title: not null } && item.Status is QueueStatus.Queued or QueueStatus.Downloading or QueueStatus.Downloaded)
            .Select(item => VideoName.Get(item.Title, item.Video?.VideoId))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    // The video library's folders. Empty while replacing duplicates is on, since a name in the library is then free.
    private HashSet<string> GetLibraryFolders()
    {
        var library = Config.VideoLibraryPath;
        if (Config.ReplaceDuplicateVideos || string.IsNullOrWhiteSpace(library) || !Directory.Exists(library))
        {
            return [];
        }

        try
        {
            return Directory.EnumerateDirectories(library).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not list the video library to look for duplicates, so importing checks them");
            return [];
        }
    }

    // Whether the library has a video of that name. Its folder alone is no proof, as an import that broke off leaves one.
    [SuppressMessage("Security", "CA3003:Review code for file path injection vulnerabilities", Justification = "The name is one of the library's own folders.")]
    private static bool IsInLibrary(HashSet<string> folders, string name)
    {
        if (!folders.TryGetValue(name, out var folder))
        {
            return false;
        }

        try
        {
            return VideoDestination.HoldsVideo(Path.Combine(Config.VideoLibraryPath, folder), folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    // Refuses a download of a kind that is off in Settings.
    private static void RequireKind(MediaKind kind)
    {
        if (!IsEnabled(kind))
        {
            throw UserMessages.Argument(kind == MediaKind.Video ? TranslationKeys.ErrorVideoOff : TranslationKeys.ErrorAudioOff);
        }
    }

    /// <summary>Returns whether a kind of download is on in Settings.</summary>
    internal static bool IsEnabled(MediaKind kind) => kind == MediaKind.Video ? Config.VideoEnabled : Config.AudioEnabled;

    /// <summary>
    /// Returns whether a normalized YouTube link names one video, as opposed to a playlist or a channel.
    /// </summary>
    internal static bool IsSingleVideoUrl(string url)
    {
        var uri = new Uri(url);
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            return segments.Length == 1;
        }

        return segments switch
        {
            ["watch"] => uri.Query.TrimStart('?').Split('&').Any(p => p.StartsWith("v=", StringComparison.Ordinal) && p.Length > 2),
            ["shorts" or "live" or "embed" or "v", _] => true,
            _ => false
        };
    }

    private static QueueItem CreateVideoItem(string url, string? title, bool userTitled, VideoInfo video)
    {
        var now = UtcTime.Format(DateTime.UtcNow);
        return new QueueItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Kind = MediaKind.Video,
            Url = url,
            Title = string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            UserTitled = userTitled,
            FileName = Guid.NewGuid().ToString("N") + video.Options.Container.ToFileExtension(),
            Status = QueueStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Video = video
        };
    }

    /// <summary>
    /// Reads a playlist or channel. Videos that cannot be watched, such as private ones and ones that have not aired, are left out.
    /// </summary>
    /// <param name="url">The normalized link.</param>
    /// <param name="maxItems">The limit the caller checks, or 0 for none. One video past it is read, to tell an oversized playlist without reading all of it.</param>
    /// <param name="cancellationToken">Stops yt-dlp.</param>
    /// <returns>The playlist, or null when YouTube does not give it.</returns>
    internal async Task<PlaylistListing?> ReadPlaylistAsync(string url, int maxItems, CancellationToken cancellationToken)
    {
        var options = maxItems > 0 ? new OptionSet { PlaylistItems = string.Create(CultureInfo.InvariantCulture, $"1:{maxItems + 1}") } : null;
        var data = await FetchDataAsync(url, options, cancellationToken).ConfigureAwait(false);
        if (data?.Entries == null)
        {
            return null;
        }

        var entries = Flatten(data.Entries).ToList();
        return new PlaylistListing(data.Title, entries.Select(ToListedVideo).OfType<ListedVideo>().ToList(), entries.Count);
    }

    // Reads the title of one video, or returns null when YouTube does not give it.
    private async Task<string?> ReadTitleAsync(string url, CancellationToken cancellationToken)
        => (await FetchDataAsync(url, new OptionSet { NoPlaylist = true }, cancellationToken).ConfigureAwait(false))?.Title;

    // Asks yt-dlp what a link holds, without downloading it.
    private async Task<VideoData?> FetchDataAsync(string url, OptionSet? options, CancellationToken cancellationToken)
    {
        try
        {
            await EnsureYtDlpAsync(cancellationToken).ConfigureAwait(false);
            var toolOptions = await CreateToolOptionsAsync(cancellationToken).ConfigureAwait(false);
            var ytdl = CreateYoutubeDL();
            var result = await ReadDataAsync(ytdl, url, options == null ? toolOptions : toolOptions.OverrideOptions(options), cancellationToken).ConfigureAwait(false);
            if (result.Data != null)
            {
                return result.Data;
            }

            _logger.LogWarning("Could not read {Url}: {Errors}", FormatUtilities.SanitizeForLog(url), FormatUtilities.SanitizeForLog(string.Join("; ", result.ErrorOutput)));
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read {Url}", FormatUtilities.SanitizeForLog(url));
            return null;
        }
    }

    // Reads what a link or a search holds as YoutubeDLSharp's own fetch does. That one parses on a background thread,
    // where one line that is not JSON ends Jellyfin.
    private async Task<YtDlpData> ReadDataAsync(ManagedYoutubeDL ytdl, string url, OptionSet overrides, CancellationToken cancellationToken)
    {
        var options = ytdl.GetDefaultDownloadOptions();
        options.DumpSingleJson = true;
        options.FlatPlaylist = true;
        options = options.OverrideOptions(overrides);

        string? json = null;
        var run = await YtDlpRunner.RunAsync(
            ytdl.YoutubeDLPath,
            options + " -- \"" + url + "\"",
            _logger,
            cancellationToken,
            line => json = line.StartsWith('{') ? line : json).ConfigureAwait(false);
        if (!run.Success || json == null)
        {
            return new YtDlpData(false, null, run.ErrorOutput);
        }

        try
        {
            return new YtDlpData(true, JsonConvert.DeserializeObject<VideoData>(json), run.ErrorOutput);
        }
        catch (JsonException ex)
        {
            return new YtDlpData(false, null, [.. run.ErrorOutput, ex.Message]);
        }
    }

    // Downloads one link.
    private Task<YtDlpRunResult> RunDownloadAsync(ManagedYoutubeDL ytdl, OptionSet options, string url, CancellationToken cancellationToken, Action<string>? onOutput = null)
        => YtDlpRunner.RunAsync(ytdl.YoutubeDLPath, options + " -- \"" + url + "\"", _logger, cancellationToken, onOutput);

    // Marks an item that is still live as failed, so it can be downloaded once the stream has ended.
    private void FailLiveStream(QueueItem item)
    {
        DeleteCachedFiles(item);
        _dbProvider.Database.UpdateStatus(item.Id, QueueStatus.Error, StolonTranslations.Get(TranslationKeys.ErrorLiveStream));
        _logger.LogDebug("Passed over {Url}, which is a live stream", FormatUtilities.SanitizeForLog(item.Url));
    }

    // A channel lists its tabs (Videos, Shorts, Live) as playlists of their own.
    private static IEnumerable<VideoData> Flatten(IEnumerable<VideoData>? entries)
        => (entries ?? []).Where(entry => entry != null).SelectMany(entry => entry.Entries == null ? [entry] : Flatten(entry.Entries));

    // Entry links come from yt-dlp's output, so only one that is a clean link to a single video is used. A private or
    // deleted video is listed with a title in brackets and nothing else.
    private static ListedVideo? ToListedVideo(VideoData entry)
    {
        if (!IsValidVideoId(entry.ID) || entry.LiveStatus is LiveStatus.IsUpcoming or LiveStatus.IsLive || entry.Title is "[Private video]" or "[Deleted video]")
        {
            return null;
        }

        var url = new[] { entry.Url, entry.WebpageUrl, "https://www.youtube.com/watch?v=" + entry.ID }
            .Select(candidate => TryNormalizeYouTubeUrl(candidate, out var normalized) && IsSingleVideoUrl(normalized) ? normalized : null)
            .FirstOrDefault(candidate => candidate != null);
        return url == null ? null : new ListedVideo(entry.ID, url, entry.Title, entry.Channel ?? entry.Uploader);
    }

    /// <summary>
    /// Downloads one video with its extras and reads its details. The caller handles cancelling and unexpected errors.
    /// </summary>
    private async Task DownloadVideoAsync(ManagedYoutubeDL ytdl, QueueItem item, string url, OptionSet toolOptions, string cacheDir, CancellationToken cancellationToken)
    {
        var db = _dbProvider.Database;
        var video = item.Video ??= new VideoInfo { Options = VideoFormatOptions.FromConfig(Config) };
        var outputPath = Path.Combine(cacheDir, item.FileName);
        var infoJsonPath = Path.ChangeExtension(outputPath, ".info.json");

        var options = ytdl.GetDefaultDownloadOptions();
        VideoFormatOptions.Apply(options, VideoFormatOptions.Normalize(video.Options));
        VideoFormatOptions.ApplyExtras(options, Config);
        options.WriteInfoJson = true;
        options.Newline = true;

        // A queue item is one video, whatever else its link names.
        options.NoPlaylist = true;
        options.PlaylistItems = "1";
        options.BreakMatchFilters = NotLiveFilter;
        options.Output = Path.ChangeExtension(outputPath, ".%(ext)s");
        options = options.OverrideOptions(toolOptions);

        try
        {
            // An extra that fails (SponsorBlock not answering, a subtitle refused) makes yt-dlp report an error after a
            // complete download, so the finished file decides, not the exit code.
            var finished = false;
            var result = await RunWithRetriesAsync(
                () => RunDownloadAsync(
                    ytdl,
                    options,
                    url,
                    cancellationToken,
                    line =>
                    {
                        finished |= line.StartsWith(OutputFileMarker, StringComparison.Ordinal);
                        if (ParseProgress(line) is { } percent)
                        {
                            _progress.AddOrUpdate(item.Id, percent, (_, shown) => Math.Max(shown, percent));
                        }
                    }),
                _ => finished && File.Exists(outputPath),
                run => run.ErrorOutput,
                "download " + url,
                cancellationToken).ConfigureAwait(false);

            if (result.ExitCode == FilteredExitCode)
            {
                FailLiveStream(item);
                return;
            }

            // A refused subtitle is only a warning to yt-dlp, which then reports success.
            var errors = string.Join("; ", result.ErrorOutput.Where(line => (!result.Success && line.StartsWith("ERROR", StringComparison.Ordinal)) || line.Contains(SubtitleWarning, StringComparison.Ordinal)));
            if (!finished || !File.Exists(outputPath))
            {
                DeleteCachedFiles(item);
                var reason = errors.Length > 0 ? errors : string.Join("; ", result.ErrorOutput);
                db.UpdateStatus(item.Id, QueueStatus.Error, "Download failed: " + reason);
                _logger.LogWarning("Download failed for {Url}: {Errors}", FormatUtilities.SanitizeForLog(url), FormatUtilities.SanitizeForLog(reason));
                return;
            }

            if (!VideoInfoReader.Read(infoJsonPath, item))
            {
                _logger.LogDebug("No details for {Url}: its info.json could not be read", FormatUtilities.SanitizeForLog(url));
            }

            File.Delete(infoJsonPath);
            item.MatchNote = errors.Length == 0 ? null : "The video is complete, but something extra could not be added. " + errors;
            if (Config.SaveVideoPoster)
            {
                await SavePosterAsync(outputPath, video.Duration, cancellationToken).ConfigureAwait(false);
            }

            db.UpdateVideo(item);
            db.UpdateStatus(item.Id, QueueStatus.Downloaded);
            _logger.LogDebug("Downloaded video {Url} as {FileName}", FormatUtilities.SanitizeForLog(url), item.FileName);
            await NotifyDownloadedAsync(item).ConfigureAwait(false);
        }
        finally
        {
            _progress.TryRemove(item.Id, out _);
        }
    }

    /// <summary>
    /// Saves a frame of a downloaded video beside it, cropped to 16:9 around its center. A video without one still imports.
    /// </summary>
    /// <param name="videoPath">The video in the cache.</param>
    /// <param name="duration">Its length in seconds, when known.</param>
    /// <param name="cancellationToken">Stops ffmpeg.</param>
    internal async Task SavePosterAsync(string videoPath, double? duration, CancellationToken cancellationToken)
    {
        var ffmpeg = _mediaEncoder.EncoderPath;
        if (string.IsNullOrEmpty(ffmpeg) || !File.Exists(ffmpeg))
        {
            _logger.LogWarning("No poster for {File}: Jellyfin has no ffmpeg", Path.GetFileName(videoPath));
            return;
        }

        // A tenth of the way in is past most intros. The filter then picks the most typical of the frames after it, which
        // passes over a black or blurred one.
        var poster = Path.ChangeExtension(videoPath, PosterExtension);
        foreach (var start in new[] { (duration ?? 0) / 10, 0 })
        {
            try
            {
                await RunProcessAsync(
                    ffmpeg,
                    ["-v", "error", "-y", "-ss", start.ToString("0.###", CultureInfo.InvariantCulture), "-i", videoPath, "-an", "-sn", "-vf", "thumbnail=50,crop='min(iw,ih*16/9)':'min(ih,iw*9/16)'", "-frames:v", "1", "-q:v", "2", poster],
                    _posterTimeout,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogWarning(ex, "Could not save a poster for {File}", Path.GetFileName(videoPath));
            }

            if (File.Exists(poster) && new FileInfo(poster).Length > 0)
            {
                return;
            }
        }

        File.Delete(poster);
    }

    // Tells whoever asked that a download is complete. The download stands whatever they do.
    private async Task NotifyDownloadedAsync(QueueItem item)
    {
        if (Downloaded == null)
        {
            return;
        }

        try
        {
            await Downloaded(item).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not finish {Id} after its download", item.Id);
        }
    }

    /// <summary>
    /// Clears what YouTube said about a video, for a link that changes. Its options and playlist stay.
    /// </summary>
    private void ForgetVideoDetails(QueueItem item)
    {
        var old = item.Video!;
        item.Video = new VideoInfo { Options = old.Options, Playlist = old.Playlist };
        if (!item.UserTitled)
        {
            item.Title = null;
        }

        _dbProvider.Database.UpdateVideo(item);
    }

    private int? GetProgress(string id) => _progress.TryGetValue(id, out var percent) ? percent : null;

    /// <summary>
    /// Reads the percentage from a yt-dlp progress line. It stops at 99, since the file is merged after the last download.
    /// </summary>
    internal static int? ParseProgress(string line)
        => ProgressRegex().Match(line) is { Success: true } match
            ? Math.Min(99, int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture))
            : null;

    [GeneratedRegex(@"\A\[download\]\s+(\d{1,3})(?:\.\d+)?% of")]
    private static partial Regex ProgressRegex();
}
