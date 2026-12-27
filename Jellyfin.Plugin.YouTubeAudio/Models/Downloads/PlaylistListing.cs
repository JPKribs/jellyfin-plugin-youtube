using System.Collections.Generic;

namespace Jellyfin.Plugin.YouTubeAudio.Models;

/// <summary>
/// A YouTube playlist or channel as yt-dlp lists it.
/// </summary>
/// <param name="Title">The playlist's name, when YouTube gives one.</param>
/// <param name="Videos">Its videos that can be watched now, in order.</param>
/// <param name="Listed">How many entries were read, with the private, deleted, live and upcoming ones.</param>
internal sealed record PlaylistListing(string? Title, IReadOnlyList<ListedVideo> Videos, int Listed);
