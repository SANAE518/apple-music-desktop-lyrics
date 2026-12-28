namespace AppleMusicLyrics.Models;

public sealed class LyricWord
{
    public double StartTime { get; set; } // ms
    public double EndTime { get; set; }   // ms
    public string Word { get; set; } = string.Empty;
}

public sealed class LyricLineDto
{
    public string Key { get; set; } = string.Empty;
    public double StartTime { get; set; } // ms
    public double EndTime { get; set; }   // ms
    public string Original { get; set; } = string.Empty;
    public List<LyricWord> Words { get; set; } = new();
    public string RomanLyric { get; set; } = string.Empty;
    public string TranslatedLyric { get; set; } = string.Empty;
    public bool IsBG { get; set; }
    public bool IsDuet { get; set; }
    public string Agent { get; set; } = string.Empty;
}

public sealed class LyricDocumentDto
{
    public long RequestId { get; set; }
    public string SongKey { get; set; } = string.Empty;
    public string PrimarySource { get; set; } = "none"; // "amll-db" | "apple-api" | "apple-cache" | "netease" | "qq" | "lrclib" | "custom-*" | "none"
    public string? TranslationSource { get; set; }
    public string? RomajiSource { get; set; }
    public string? CatalogId { get; set; }
    public string? Language { get; set; }
    public bool HasWordTiming { get; set; }
    public bool HasTranslation { get; set; }
    public bool HasRomaji { get; set; }
    public bool NeedsRomajiFallback { get; set; }
    public List<LyricLineDto> Lines { get; set; } = new();
    public string StatusMessage { get; set; } = string.Empty;
    public int CacheVersion { get; set; }
    public bool IsFinal { get; set; } = true;
    public long? LastUpgradeAttemptUnixMs { get; set; }
}

public sealed class LyricSearchCandidate
{
    public string Source { get; set; } = string.Empty; // "apple-cache" | "amll-db" | "netease" | "qq" | "lrclib"
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string Album { get; set; } = string.Empty;
    public double DurationMs { get; set; }
    public bool HasWordTiming { get; set; }
    public bool HasTranslation { get; set; }
    public bool HasRomaji { get; set; }
    public string? Preview { get; set; }
    // Internal payload for instant apply when already fetched (e.g. cache file path or raw text)
    public string? ExtraPayload { get; set; }
}
