namespace AppleMusicLyrics.Models;

public sealed class PlaybackSnapshot
{
    public bool HasSession { get; set; }
    public bool IsAppleMusic { get; set; }
    public string SourceAppId { get; set; } = string.Empty;
    public bool IsPlaying { get; set; }
    public string PlaybackStatus { get; set; } = "Closed";

    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public string AlbumArtist { get; set; } = string.Empty;

    /// <summary>
    /// Normalized song key "title|artist" for offset and cache lookups.
    /// </summary>
    public string SongKey { get; set; } = string.Empty;

    /// <summary>
    /// Anchor playback position P0 in milliseconds at AnchorEpochMs.
    /// </summary>
    public double PositionMs { get; set; }

    /// <summary>
    /// Total track duration in milliseconds.
    /// </summary>
    public double DurationMs { get; set; }

    /// <summary>
    /// Monotonic host tick (ms) corresponding to PositionMs, plus UTC epoch ms for cross-process sync.
    /// </summary>
    public long AnchorUnixMs { get; set; }

    /// <summary>
    /// True only on genuine discontinuity / user seek (prevents AMLL interlude dot flicker).
    /// </summary>
    public bool IsSeek { get; set; }

    /// <summary>
    /// Optional base64 data URI of track cover art.
    /// </summary>
    public string? CoverDataUrl { get; set; }
}
