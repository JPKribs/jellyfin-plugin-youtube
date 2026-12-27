using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.YouTubeAudio.Models;
using Jellyfin.Plugin.YouTubeAudio.Services.Videos;
using Xunit;

namespace Jellyfin.Plugin.YouTubeAudio.Tests;

/// <summary>
/// Tests for downloading videos with a stand-in yt-dlp, and for editing and importing them.
/// </summary>
[Collection("Plugin")]
public sealed class VideoServiceTests : IDisposable
{
    private readonly string _scripts = Path.Combine(Path.GetTempPath(), $"yta-vtools-{Guid.NewGuid():N}");
    private readonly string? _fakeDeno;

    public VideoServiceTests()
    {
        Directory.CreateDirectory(_scripts);

        // A Deno beside the plugin stops the service from downloading the real one.
        var deno = Path.Combine(AppContext.BaseDirectory, "deno");
        if (!OperatingSystem.IsWindows() && !File.Exists(deno))
        {
            File.WriteAllText(deno, "#!/bin/sh\necho deno 0.0.0\n");
            _fakeDeno = deno;
        }
    }

    public void Dispose()
    {
        if (_fakeDeno != null)
        {
            File.Delete(_fakeDeno);
        }

        Directory.Delete(_scripts, recursive: true);
    }

    // MARK: Download

    /// <summary>
    /// A video downloads through its own options and comes out with YouTube's details and its raw title.
    /// True: it is ready to import, with its file, channel and date, and its info.json is gone.
    /// False: it is extracted as audio, or its title is cleaned like a song's.
    /// </summary>
    [SkippableFact]
    public async Task ProcessQueue_Video_DownloadsWithItsOptionsAndDetails()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        var argsFile = Path.Combine(_scripts, "args");
        using var fx = Fixture("for a in \"$@\"; do printf '%s\\n' \"$a\"; done > '" + argsFile + "'\n" + WriteVideo + "\nexit 0");
        var item = (await fx.Service.QueueVideosAsync("https://youtu.be/abc", new VideoOptions { MaxHeight = 720, Container = VideoContainer.Mkv }, null)).Items[0];
        Assert.Equal("Video", item.Kind);
        Assert.EndsWith(".mkv", item.FileName, StringComparison.Ordinal);

        await fx.Service.ProcessQueueAsync(CancellationToken.None, [item.Id]);

        var args = await File.ReadAllLinesAsync(argsFile);
        string After(string arg) => args[Array.IndexOf(args, arg) + 1];
        Assert.DoesNotContain("-x", args);
        Assert.Equal("res:720,vcodec:h264,acodec:aac", After("-S"));
        Assert.Equal("mkv", After("--remux-video"));
        Assert.Contains("--no-playlist", args);
        Assert.DoesNotContain("--write-thumbnail", args);
        Assert.DoesNotContain("--write-subs", args);
        Assert.Equal(["--", "https://youtu.be/abc"], args[^2..]);

        var video = Assert.Single(fx.Videos.GetVideos());
        Assert.Equal("Piano Channel - Clair de lune (Official Video) [4K]", video.Title);
        Assert.Equal("2026-05-17", video.Date);
        Assert.Equal(video.Title + "/" + video.Title + ".mkv", video.Destination);
        Assert.Null(video.Note);
        Assert.DoesNotContain(Directory.GetFiles(fx.CacheDir), f => f.EndsWith(".info.json", StringComparison.Ordinal));
        Assert.Empty(await fx.Service.GetDownloadedItemsAsync());
    }

    /// <summary>
    /// An extra that fails after the video finished does not lose the video.
    /// True: the finished video is kept with a note saying what went wrong.
    /// False: it is marked failed and deleted.
    /// </summary>
    [SkippableFact]
    public async Task ProcessQueue_ExtraFails_KeepsTheVideoWithANote()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture(WriteVideo + "\necho 'ERROR: Unable to communicate with SponsorBlock API' >&2\nexit 1");
        var item = (await fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "My title")).Items[0];

        await fx.Service.ProcessQueueAsync(CancellationToken.None, [item.Id]);

        var video = Assert.Single(fx.Videos.GetVideos());
        Assert.Equal("My title", video.Title);
        Assert.Contains("SponsorBlock", video.Note, StringComparison.Ordinal);
    }

    /// <summary>
    /// yt-dlp can exit cleanly without a merged file, which must not count as a download.
    /// True: the item fails and its pieces are deleted.
    /// False: it waits in Import with no file behind it.
    /// </summary>
    [SkippableFact]
    public async Task ProcessQueue_NoFinishedFile_Fails()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture("printf part > \"$(printf '%s' \"$out\" | sed 's/%(ext)s/f137.mp4/')\"\necho 'ERROR: Postprocessing: Conversion failed!' >&2\nexit 0");
        var item = (await fx.Service.QueueVideosAsync("https://youtu.be/abc", null, null)).Items[0];

        await fx.Service.ProcessQueueAsync(CancellationToken.None, [item.Id]);

        var failed = fx.Db.GetItemById(item.Id)!;
        Assert.Equal(QueueStatus.Error, failed.Status);
        Assert.Contains("Conversion failed", failed.ErrorMessage, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(fx.CacheDir));
    }

    /// <summary>
    /// A playlist queues every video in order with the playlist's name, and one that cannot be read is refused.
    /// True: private videos are passed over, and the approved user limit applies.
    /// False: the playlist link is queued as if it were one video.
    /// </summary>
    [SkippableFact]
    public async Task QueueVideos_Playlist_QueuesEachVideo()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        const string Playlist = """{"_type":"playlist","id":"PL1","title":"Evening Concerts","entries":[{"_type":"url","id":"aaa","title":"One","channel":"Piano Channel"},{"_type":"url","id":"bbb","title":"Two"},{"_type":"url","id":"ccc","title":"[Private video]"}]}""";
        using (var fx = Fixture("printf '%s\\n' '" + Playlist + "'\nexit 0"))
        {
            var items = (await fx.Service.QueueVideosAsync("https://www.youtube.com/playlist?list=PL1", null, "Ignored")).Items;

            Assert.Equal(["One", "Two"], items.Select(i => i.Title));
            Assert.Equal("Evening Concerts", fx.Db.GetItemById(items[1].Id)!.Video!.Playlist);
            await Assert.ThrowsAsync<Services.PlaylistTooLargeException>(() => fx.Service.QueueVideosAsync("https://www.youtube.com/playlist?list=PL1", null, null, 1));
        }

        using (var fx = Fixture("echo 'ERROR: private' >&2\nexit 1"))
        {
            await Assert.ThrowsAsync<ArgumentException>(() => fx.Service.QueueVideosAsync("https://www.youtube.com/playlist?list=PL1", null, null));
            Assert.Empty(fx.Db.GetAllItems());
        }
    }

    // MARK: Duplicates

    /// <summary>
    /// A video whose name is taken is not queued, whatever its case.
    /// True: a single video is refused with its name, and a playlist queues only its new videos and counts the rest.
    /// False: the same video downloads again only to be skipped at import.
    /// </summary>
    [SkippableFact]
    public async Task QueueVideos_NameTaken_IsLeftOut()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        const string Playlist = """{"_type":"playlist","id":"PL1","title":"Mix","entries":[{"_type":"url","id":"aaa","title":"One"},{"_type":"url","id":"bbb","title":"two"},{"_type":"url","id":"ccc","title":"Three"},{"_type":"url","id":"ddd","title":"three"}]}""";
        using var fx = Fixture("printf '%s\\n' '" + Playlist + "'\nexit 0");
        await fx.Service.QueueVideosAsync("https://youtu.be/xyz", null, "One");
        var folder = Directory.CreateDirectory(Path.Combine(fx.VideoLibrary, "Two"));
        await File.WriteAllTextAsync(Path.Combine(folder.FullName, "Two.mp4"), "family video");

        var error = await Assert.ThrowsAsync<ArgumentException>(() => fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "TWO"));
        var result = await fx.Service.QueueVideosAsync("https://www.youtube.com/playlist?list=PL1", null, null);

        Assert.Contains("TWO", error.Message, StringComparison.Ordinal);
        Assert.Equal(["Three"], result.Items.Select(i => i.Title));
        Assert.Equal(3, result.Duplicates);
    }

    /// <summary>
    /// With duplicates replaced, a name in the library may be queued again, but not one already in the queue.
    /// True: the first is queued and the second refused.
    /// False: two downloads replace each other at import.
    /// </summary>
    [Fact]
    public async Task QueueVideos_ReplacingDuplicates_AllowsANameInTheLibraryOnce()
    {
        using var fx = new ServiceFixture(c => c.ReplaceDuplicateVideos = true);
        Directory.CreateDirectory(Path.Combine(fx.VideoLibrary, "One"));
        await File.WriteAllTextAsync(Path.Combine(fx.VideoLibrary, "One", "One.mp4"), "old");

        Assert.Single((await fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "One")).Items);
        await Assert.ThrowsAsync<ArgumentException>(() => fx.Service.QueueVideosAsync("https://youtu.be/def", null, "one"));
    }

    /// <summary>
    /// A kind that is off downloads nothing.
    /// True: both queues refuse a link of theirs.
    /// False: a watch or an old page still fills a library that was turned off.
    /// </summary>
    [Fact]
    public async Task Queue_KindOff_IsRefused()
    {
        using var fx = new ServiceFixture(c => { c.VideoEnabled = false; c.AudioEnabled = false; });

        await Assert.ThrowsAsync<ArgumentException>(() => fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "One"));
        await Assert.ThrowsAsync<ArgumentException>(() => fx.Service.QueueUrlAsync("https://youtu.be/abc"));
        Assert.Empty(fx.Db.GetAllItems());
    }

    /// <summary>
    /// A kind turned off after something was queued downloads nothing more.
    /// True: the video stays queued, starting it or changing its link is refused, and it downloads once video is on again.
    /// False: a library that was turned off keeps filling.
    /// </summary>
    [SkippableFact]
    public async Task Process_KindTurnedOff_LeavesItQueued()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture(WriteVideo + "\nexit 0");
        var item = (await fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "One")).Items[0];
        fx.Plugin.Configuration.VideoEnabled = false;

        await fx.Service.ProcessQueueAsync(CancellationToken.None, [item.Id]);
        await fx.Service.ProcessQueueAsync(CancellationToken.None);
        Assert.Equal(QueueStatus.Queued, fx.Db.GetItemById(item.Id)!.Status);
        Assert.Throws<ArgumentException>(() => fx.Service.StartProcessing([item.Id]));
        Assert.Throws<ArgumentException>(() => fx.Service.ChangeUrl(item.Id, "https://youtu.be/def"));

        fx.Plugin.Configuration.VideoEnabled = true;
        await fx.Service.ProcessQueueAsync(CancellationToken.None, [item.Id]);
        Assert.Equal(QueueStatus.Downloaded, fx.Db.GetItemById(item.Id)!.Status);
    }

    /// <summary>
    /// A live stream is passed over, as one can last for years.
    /// True: the item says why it failed, and the next one downloads.
    /// False: the queue waits for the stream to end, or a song without a file is ready to import.
    /// </summary>
    [SkippableTheory]
    [InlineData(MediaKind.Audio)]
    [InlineData(MediaKind.Video)]
    public async Task Process_LiveStream_IsPassedOver(MediaKind kind)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture("case \"$*\" in *'--break-match-filters !is_live'*) ;; *) sleep 60;; esac\ncase \"$*\" in *live1*) exit 101;; esac\n" + WriteVideo + "\nexit 0");
        var ids = kind == MediaKind.Video
            ? new[] { (await fx.Service.QueueVideosAsync("https://youtu.be/live1", null, "Radio")).Items[0].Id, (await fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "One")).Items[0].Id }
            : [(await fx.Service.QueueUrlAsync("https://youtu.be/live1"))[0].Id];

        await fx.Service.ProcessQueueAsync(CancellationToken.None, ids);

        var live = fx.Db.GetItemById(ids[0])!;
        Assert.Equal(QueueStatus.Error, live.Status);
        Assert.Contains("live stream", live.ErrorMessage, StringComparison.Ordinal);
        Assert.All(ids.Skip(1), id => Assert.Equal(QueueStatus.Downloaded, fx.Db.GetItemById(id)!.Status));
    }

    /// <summary>
    /// Deleting an item stops its download.
    /// True: yt-dlp stops at once, nothing is left in the cache, and the next item downloads.
    /// False: the download goes on, and leaves a file nothing lists.
    /// </summary>
    [SkippableFact]
    public async Task Delete_WhileDownloading_StopsIt()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture("case \"$*\" in *slow1*) printf part > \"$(printf '%s' \"$out\" | sed 's/%(ext)s/mp4.part/')\"; sleep 30;; esac\n" + WriteVideo + "\nexit 0");
        var slow = (await fx.Service.QueueVideosAsync("https://youtu.be/slow1", null, "Slow")).Items[0].Id;
        var next = (await fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "Next")).Items[0].Id;
        var run = fx.Service.ProcessQueueAsync(CancellationToken.None, [slow, next]);
        for (var tries = 0; tries < 200 && Directory.GetFiles(fx.CacheDir).Length == 0; tries++)
        {
            await Task.Delay(25);
        }

        fx.Service.DeleteCachedFile(slow);
        await run.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(next, Assert.Single(fx.Db.GetAllItems()).Id);
        Assert.Equal(QueueStatus.Downloaded, fx.Db.GetItemById(next)!.Status);
        Assert.All(Directory.GetFiles(fx.CacheDir), file => Assert.StartsWith(Path.GetFileNameWithoutExtension(fx.Db.GetItemById(next)!.FileName), Path.GetFileName(file), StringComparison.Ordinal));
    }

    /// <summary>
    /// A line from yt-dlp that is not JSON is passed over when a link is read.
    /// True: the playlist is still read.
    /// False: Jellyfin ends, as an exception on a background thread does that.
    /// </summary>
    [SkippableFact]
    public async Task QueueUrl_StrayLineBeforeTheJson_StillReadsThePlaylist()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture("""echo 'a stray line'; echo '{"_type":"playlist","id":"PL1","title":"E","entries":[{"_type":"url","id":"aaa","title":"One"},{"_type":"url","id":"bbb","title":"Two"}]}'; exit 0""");

        Assert.Equal(2, (await fx.Service.QueueUrlAsync("https://www.youtube.com/playlist?list=PL1")).Count);
    }

    /// <summary>
    /// A link to a video opened from a playlist is that one video.
    /// True: one item is queued for each kind, without the playlist being read.
    /// False: a link copied while a playlist played queues all of it.
    /// </summary>
    [SkippableFact]
    public async Task Queue_VideoLinkNamingAPlaylist_QueuesOneVideo()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture("""echo '{"_type":"playlist","id":"PL1","title":"E","entries":[{"_type":"url","id":"aaa","title":"One"},{"_type":"url","id":"bbb","title":"Two"}]}'; exit 0""");

        Assert.Single((await fx.Service.QueueVideosAsync("https://www.youtube.com/watch?v=aaa&list=PL1", null, "One")).Items);
        Assert.Single(await fx.Service.QueueUrlAsync("https://www.youtube.com/watch?v=aaa&list=PL1"));
    }

    /// <summary>
    /// The playlist limit counts every entry that was read, and live streams in a playlist are left out.
    /// True: three entries are over a limit of two though one is private, and without a limit only the two videos queue.
    /// False: a playlist over the limit is cut short without a word.
    /// </summary>
    [SkippableFact]
    public async Task QueueVideos_LimitCountsPrivateVideos()
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture("""echo '{"_type":"playlist","id":"PL1","title":"E","entries":[{"_type":"url","id":"aaa","title":"One"},{"_type":"url","id":"ccc","title":"[Private video]"},{"_type":"url","id":"bbb","title":"Two"},{"_type":"url","id":"ddd","title":"Radio","live_status":"is_live"}]}'; exit 0""");

        await Assert.ThrowsAsync<Services.PlaylistTooLargeException>(() => fx.Service.QueueVideosAsync("https://www.youtube.com/playlist?list=PL1", null, null, 3));
        Assert.Equal(2, (await fx.Service.QueueVideosAsync("https://www.youtube.com/playlist?list=PL1", null, null)).Items.Count);
    }

    /// <summary>
    /// yt-dlp only warns about a subtitle it could not download, and reports success.
    /// True: the video's note says so, and another warning adds none.
    /// False: a video without its subtitles looks complete.
    /// </summary>
    [SkippableTheory]
    [InlineData("WARNING: Unable to download video subtitles for 'en': HTTP Error 429: Too Many Requests", true)]
    [InlineData("WARNING: ffmpeg is old", false)]
    public async Task Process_SubtitleRefused_IsNoted(string warning, bool noted)
    {
        Skip.If(OperatingSystem.IsWindows(), "Uses a shell script as yt-dlp.");
        using var fx = Fixture(WriteVideo + "\necho \"" + warning + "\" >&2\nexit 0");
        var item = (await fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "One")).Items[0];

        await fx.Service.ProcessQueueAsync(CancellationToken.None, [item.Id]);

        Assert.Equal(noted, Assert.Single(fx.Videos.GetVideos()).Note?.Contains("429", StringComparison.Ordinal) == true);
        Assert.Equal(!noted, fx.Videos.GetVideos()[0].Note == null);
    }

    // MARK: Import

    /// <summary>
    /// Replacing a video takes its details and poster away with it.
    /// True: with both extras off, only the new video is left.
    /// False: the new video shows the old one's description and picture.
    /// </summary>
    [Fact]
    public async Task Import_Replacing_LeavesNothingOfTheOldVideo()
    {
        using var fx = new ServiceFixture(c => c.ReplaceDuplicateVideos = true);
        await fx.Videos.ImportAsync([fx.AddVideo("One", "old").Id], null);
        fx.Plugin.Configuration.SaveVideoNfo = false;
        var again = fx.AddVideo("One", "new");
        foreach (var extra in Directory.GetFiles(fx.CacheDir, Path.GetFileNameWithoutExtension(again.FileName) + ".*").Where(f => !f.EndsWith(".mp4", StringComparison.Ordinal)))
        {
            File.Delete(extra);
        }

        await fx.Videos.ImportAsync([again.Id], null);

        Assert.Equal(["One/One.mp4"], fx.VideoFiles());
    }

    /// <summary>
    /// What an import the server did not live to finish left behind does not take the name.
    /// True: the video can be queued and imported, and the half copied file is gone.
    /// False: it is skipped as a duplicate for good. A folder with files of its own is still left alone.
    /// </summary>
    [Fact]
    public async Task Import_LeftoversInTheFolder_AreNotADuplicate()
    {
        using var fx = new ServiceFixture(c => c.YtDlpPath = "/nonexistent/yt-dlp");
        var folder = Directory.CreateDirectory(Path.Combine(fx.VideoLibrary, "One")).FullName;
        await File.WriteAllTextAsync(Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".tmp"), "half");
        await File.WriteAllTextAsync(Path.Combine(folder, "One.nfo"), "old");
        await File.WriteAllTextAsync(Path.Combine(folder, "One-poster.jpeg"), "old");
        await File.WriteAllTextAsync(Path.Combine(folder, "One.en.srt"), "old");
        await File.WriteAllTextAsync(Path.Combine(folder, ".DS_Store"), "mac");
        Directory.CreateDirectory(Path.Combine(fx.VideoLibrary, "Trip"));
        await File.WriteAllTextAsync(Path.Combine(fx.VideoLibrary, "Trip", "holiday.mov"), "family");

        var queued = Assert.Single((await fx.Service.QueueVideosAsync("https://youtu.be/abc", null, "One")).Items);
        await Assert.ThrowsAsync<ArgumentException>(() => fx.Service.QueueVideosAsync("https://youtu.be/def", null, "Trip"));
        fx.Service.DeleteCachedFile(queued.Id);
        var trip = fx.AddVideo("Trip", "def");
        var result = await fx.Videos.ImportAsync([fx.AddVideo("One", "abc").Id, trip.Id], null);

        Assert.Single(result.ImportedIds);
        Assert.Equal([trip.Id], result.SkippedIds);
        Assert.Equal([".DS_Store", "One-poster.jpeg", "One.en.srt", "One.mp4", "One.nfo"], Directory.GetFiles(folder).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("poster", await File.ReadAllTextAsync(Path.Combine(folder, "One-poster.jpeg")));
    }

    /// <summary>
    /// A video being moved into the library cannot be changed.
    /// True: editing, deleting and changing its link are refused until the import is over.
    /// False: the change is lost, or a deleted video reaches the library.
    /// </summary>
    [Fact]
    public void Change_WhileImporting_IsRefused()
    {
        using var fx = new ServiceFixture();
        var item = fx.AddVideo("One", "abc");
        fx.Service.BeginImport(item.Id);

        Assert.Throws<InvalidOperationException>(() => fx.Videos.Update([new() { Id = item.Id, Title = "Two" }]));
        Assert.Throws<InvalidOperationException>(() => fx.Service.DeleteCachedFile(item.Id));
        Assert.Throws<InvalidOperationException>(() => fx.Service.ChangeUrl(item.Id, "https://youtu.be/def"));
        Assert.Equal("One", Assert.Single(fx.Videos.GetVideos()).Title);

        fx.Service.EndImport(item.Id);
        Assert.Equal("Two", fx.Videos.Update([new() { Id = item.Id, Title = "Two" }])[0].Title);
    }

    /// <summary>
    /// Importing gives a video a folder with its name, holding it, its details, its poster and its subtitles.
    /// True: all four files share the folder's name, the cache and queue are empty, and the preview matched the result.
    /// False: something is left behind or lands elsewhere.
    /// </summary>
    [Fact]
    public async Task Import_PlacesTheVideoAndItsFilesTogether()
    {
        using var fx = new ServiceFixture();
        var item = fx.AddVideo("Clair de lune", "abc", playlist: "Evening Concerts");
        var preview = fx.Videos.GetVideos().Single();

        var result = await fx.Videos.ImportAsync([item.Id], null);

        Assert.Empty(result.Errors);
        Assert.Equal([item.Id], result.ImportedIds);
        const string Name = "Clair de lune/Clair de lune";
        Assert.Equal(new[] { Name + "-poster.jpeg", Name + ".en.srt", Name + ".mp4", Name + ".nfo" }.Order(StringComparer.Ordinal), fx.VideoFiles());
        Assert.Equal(Name + ".mp4", preview.Destination);
        Assert.True(preview.HasPoster);
        Assert.Contains("A concert &amp; more", await File.ReadAllTextAsync(Path.Combine(fx.VideoLibrary, Name + ".nfo")), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(fx.CacheDir));
        Assert.Empty(fx.Db.GetAllItems());
        Assert.Empty(fx.LibraryFiles());
    }

    /// <summary>
    /// A name the library already has follows the duplicate setting.
    /// True: the new video replaces the old one, also when the file type or case changed, or is skipped and stays in Import.
    /// False: two copies are left, or a skipped download is lost.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Import_NameTaken_FollowsTheSetting(bool replace)
    {
        using var fx = new ServiceFixture(c => c.ReplaceDuplicateVideos = replace);
        await fx.Videos.ImportAsync([fx.AddVideo("Clair de lune", "abc", content: "old", extension: ".webm").Id], null);
        var again = fx.AddVideo("Clair De Lune", "def", content: "new");
        Assert.True(fx.Videos.GetVideos().Single().InLibrary);

        var result = await fx.Videos.ImportAsync([again.Id], null);

        var videos = fx.VideoFiles().Where(f => f.EndsWith(".mp4", StringComparison.Ordinal) || f.EndsWith(".webm", StringComparison.Ordinal)).ToList();
        Assert.Equal([replace ? "Clair de lune/Clair de lune.mp4" : "Clair de lune/Clair de lune.webm"], videos);
        Assert.Equal(replace ? [again.Id] : [], result.ReplacedIds);
        Assert.Equal(replace ? [] : [again.Id], result.SkippedIds);
        Assert.Equal(replace ? 0 : 1, fx.Videos.GetVideos().Count);
    }

    /// <summary>
    /// Two videos renamed to one name do not replace each other in the same import.
    /// True: the second is skipped and stays in Import.
    /// False: the first is lost.
    /// </summary>
    [Fact]
    public async Task Import_TwoOfOneName_KeepsBoth()
    {
        using var fx = new ServiceFixture(c => c.ReplaceDuplicateVideos = true);
        var first = fx.AddVideo("Same", "abc", content: "first");
        var second = fx.AddVideo("Same", "def", content: "second");

        var result = await fx.Videos.ImportAsync([first.Id, second.Id], null);

        Assert.Equal([first.Id], result.ImportedIds);
        Assert.Equal([second.Id], result.SkippedIds);
        Assert.Equal("first", await File.ReadAllTextAsync(Path.Combine(fx.VideoLibrary, "Same", "Same.mp4")));
        Assert.NotNull(fx.Videos.GetMedia(second.Id));
    }

    /// <summary>
    /// A library folder that is gone, as with an unplugged drive, is reported and not created.
    /// True: the download stays in Import.
    /// False: the video fills the system disk where the drive was.
    /// </summary>
    [Fact]
    public async Task Import_LibraryFolderMissing_KeepsTheDownload()
    {
        using var fx = new ServiceFixture();
        var item = fx.AddVideo("Clair de lune", "abc");
        Directory.Delete(fx.VideoLibrary);

        var result = await fx.Videos.ImportAsync([item.Id], null);

        Assert.Single(result.Errors);
        Assert.False(Directory.Exists(fx.VideoLibrary));
        Assert.Single(fx.Videos.GetVideos());
    }

    /// <summary>
    /// Editing a title moves the video to a folder of that name, and a bad edit saves nothing.
    /// True: the destination follows the title, and one invalid date refuses the whole request.
    /// False: an invalid edit is half saved.
    /// </summary>
    [Fact]
    public void Update_Title_ChangesTheDestination()
    {
        using var fx = new ServiceFixture();
        var a = fx.AddVideo("One", "aaa");
        var b = fx.AddVideo("Two", "bbb");

        Assert.Equal("Second/Second.mp4", fx.Videos.Update([new() { Id = b.Id, Title = " Second " }])[0].Destination);
        Assert.Throws<ArgumentException>(() => fx.Videos.Update([new() { Id = a.Id, Title = "Changed" }, new() { Id = b.Id, Date = "yesterday" }]));
        Assert.Equal("One", fx.Db.GetItemById(a.Id)!.Title);
    }

    /// <summary>
    /// Songs and videos share the queue but not their import tools.
    /// True: each tool refuses the other's items and leaves them alone.
    /// False: a video lands in the music library or is offered as a song.
    /// </summary>
    [Fact]
    public async Task SongAndVideoTools_DoNotTouchEachOthersItems()
    {
        using var fx = new ServiceFixture();
        var video = fx.AddVideo("Clair de lune", "abc");
        var song = fx.AddDownloaded("Clair de lune", "Artist", "Album", 1);

        Assert.Null(fx.Service.GetPreviewFile(video.Id));
        Assert.Null(fx.Videos.GetMedia(song.Id));
        Assert.Empty((await fx.Service.ImportToLibraryAsync([video.Id])).ImportedIds);
        Assert.Empty((await fx.Videos.ImportAsync([song.Id], null)).ImportedIds);
        Assert.Equal([song.Id], fx.Service.GetQueuedTracks().Select(t => t.Id));
        Assert.Equal([song.Id], (await fx.Service.GetDownloadedItemsAsync()).Select(i => i.Id));
        Assert.Equal([video.Id], fx.Videos.GetVideos().Select(v => v.Id));
        Assert.Equal(2, fx.Db.GetAllItems().Count);
    }

    // Writes a finished video with its info.json, the way yt-dlp reports one.
    private const string WriteVideo = """
        ext=mp4; for a in "$@"; do if [ "$prev2" = '--remux-video' ]; then ext="$a"; fi; prev2="$a"; done
        file="$(printf '%s' "$out" | sed "s/%(ext)s/$ext/")"
        printf video > "$file"
        printf '%s' '{"id":"abc","title":"Piano Channel - Clair de lune (Official Video) [4K]","channel":"Piano Channel","upload_date":"20260517","height":720,"duration":61.5}' > "$(printf '%s' "$out" | sed 's/%(ext)s/info.json/')"
        echo "[download]  50.0% of 1MiB"
        echo "outfile: $file"
        """;

    private ServiceFixture Fixture(string body)
    {
        var path = Path.Combine(_scripts, "yt-dlp-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(path, string.Join('\n',
            "#!/bin/sh",
            "PATH=/bin:/usr/bin; export PATH",
            "out=''; prev=''; prev2=''",
            "for a in \"$@\"; do if [ \"$prev\" = '-o' ]; then out=\"$a\"; fi; prev=\"$a\"; done",
            body,
            string.Empty));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var fx = new ServiceFixture(c => c.YtDlpPath = path);
        fx.Service.LastToolUpdateCheckUtc = DateTime.UtcNow;
        return fx;
    }
}
