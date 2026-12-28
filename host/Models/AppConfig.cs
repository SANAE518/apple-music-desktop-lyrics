namespace AppleMusicLyrics.Models;

public sealed class AppConfig
{
    public int ConfigVersion { get; set; } = 8;

    // Layout: "dock-left" | "dock-right" | "floating"
    public string LayoutMode { get; set; } = "dock-right";

    // Auto-computed side of current monitor ("left" | "right") for mirrored main/sub lyric alignment
    public string ScreenSide { get; set; } = "right";

    // Dock width as percentage of monitor width (18 - 50, hard cap 50%, default 24)
    public double DockWidthPercent { get; set; } = 24.0;

    // v1.6.1 Default preferred lyrics source: "amll-db" (default) | "apple-api" | "netease" | "qq" | "lrclib" | "custom-*"
    public string DefaultLyricsSource { get; set; } = "amll-db";

    // v1.6.1 User-defined custom lyrics sources (sorted by Priority ascending)
    public List<CustomLyricsSourceConfig> CustomLyricsSources { get; set; } = new();

    // Floating window geometry & monitor/DPI memory (min 260x240)
    public int FloatingX { get; set; } = 100;
    public int FloatingY { get; set; } = 80;
    public int FloatingWidth { get; set; } = 460;
    public int FloatingHeight { get; set; } = 820;
    public string MonitorDeviceName { get; set; } = string.Empty;
    public int LastDpi { get; set; } = 96;

    // Window behavior
    public bool AlwaysOnTop { get; set; } = true;
    public bool ClickThrough { get; set; } = false;
    public bool AutoStart { get; set; } = false;

    // Backdrop style: "normal" | "clear" | "opaque" | "blur" | "acrylic"
    public string BackdropStyle { get; set; } = "normal";

    // ARGB tint color per mode (e.g. "#CC18181C")
    public string NormalColor { get; set; } = "#CC18181C";
    public string ClearColor { get; set; } = "#00000000";
    public string OpaqueColor { get; set; } = "#FF18181C";
    public string BlurColor { get; set; } = "#2418181E";
    public string AcrylicColor { get; set; } = "#781A1A22";

    // Blur strength percentage (0 = clear no blur, 50 = standard blur, 100 = heavy frosted blur)
    public int BlurStrength { get; set; } = 50;

    // v1.2: System accent sync & 5-slot FIFO custom color palette
    public bool UseSystemAccent { get; set; } = false;
    public string SystemAccentHex { get; set; } = "#FA243C";
    public List<string> CustomColorSlots { get; set; } = ["", "", "", "", ""];
    public int CustomColorSlotCursor { get; set; } = 0;

    // Strictly sharp square outer corners (0px)
    public int CornerRadius { get; set; } = 0;

    // Visual tuning
    public double TextShadowIntensity { get; set; } = 0.75; // 0.0 - 1.5
    public int FontSize { get; set; } = 26;                // 16 - 42 px

    // Dual Animation Mode:
    // "fluid"  = Apple Music 流体动效
    // "smooth" = 正常平稳切换 (低负载无跳动)
    public string AnimationMode { get; set; } = "fluid";

    // Target render frame rate mode: 60 (power-saving) | 120 (high-refresh-rate)
    public int FrameRateMode { get; set; } = 60;

    // v1.5: Silent update check ~4.5s after entering main view (default enabled)
    public bool AutoCheckUpdates { get; set; } = true;

    public bool EnableBlurDepth { get; set; } = true;
    public bool EnableSpring { get; set; } = true;
    public bool EnableScale { get; set; } = true;
    // "auto" mirrors by ScreenSide (left half -> main left / sub right; right half -> main right / sub left)
    public string TextAlign { get; set; } = "auto";        // "auto" | "left" | "center" | "right"

    // Lyrics display & local auto-sync toggles
    public bool ShowRomaji { get; set; } = true;
    public bool ShowTranslation { get; set; } = true;
    public bool AutoRomajiFallback { get; set; } = true;
    public bool EnableOnlineComplement { get; set; } = true;
    public bool AutoCalibrateLatency { get; set; } = true;

    // v1.2 Timing offset (ms): calibrated by -500ms relative to v1.1 so 0ms aligns directly with vocals.
    // Slider range: -3000ms .. +3000ms (step 50ms)
    public int GlobalOffsetMs { get; set; } = 0;
    public Dictionary<string, int> SongOffsetsMs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Remembered manual lyric overrides keyed by normalized "title|artist"
    public Dictionary<string, ManualOverrideRef> ManualOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // v1.3 Cross-track adaptive delay learning model keyed by "{lyricsSource}|{audioDeviceName}"
    public Dictionary<string, DelayLearningBucket> DelayLearningModel { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Runtime-only indicator (never stores actual secret token inside config.json)
    public bool HasAppleMusicToken { get; set; } = false;
    public string AppleStorefront { get; set; } = string.Empty;

    public string GetActiveArgb() => BackdropStyle switch
    {
        "clear" => ClearColor,
        "opaque" => OpaqueColor,
        "blur" => BlurColor,
        "acrylic" => AcrylicColor,
        _ => NormalColor
    };

    /// <summary>
    /// Returns the effective ARGB color applied to the backdrop.
    /// v1.6.1 (Fix #1): When UseSystemAccent is enabled, folds the picker's brightness (V) and alpha (A)
    /// into SystemAccentHex so vivid Windows accent colors never wash out Blur/Acrylic into bright neon fog.
    /// </summary>
    public string GetEffectiveArgb()
    {
        var raw = GetActiveArgb();
        if (!UseSystemAccent || BackdropStyle is "normal" or "clear")
            return raw;

        return Native.Win32Interop.ApplyBrightnessAndAlpha(
            SystemAccentHex,
            raw,
            forceOpaque: BackdropStyle == "opaque"
        );
    }

    public void SetActiveArgb(string argb)
    {
        switch (BackdropStyle)
        {
            case "clear": ClearColor = argb; break;
            case "opaque": OpaqueColor = argb; break;
            case "blur": BlurColor = argb; break;
            case "acrylic": AcrylicColor = argb; break;
            default: NormalColor = argb; break;
        }
    }

    public void EnsureColorSlotsNormalized()
    {
        CustomColorSlots ??= new List<string>();
        while (CustomColorSlots.Count < 5) CustomColorSlots.Add(string.Empty);
        if (CustomColorSlots.Count > 5) CustomColorSlots = CustomColorSlots.Take(5).ToList();
        if (CustomColorSlotCursor < 0 || CustomColorSlotCursor >= 5) CustomColorSlotCursor = 0;
    }

    public void SaveCustomColorSlot(string hexRgb)
    {
        EnsureColorSlotsNormalized();
        var clean = hexRgb.Trim().TrimStart('#').ToUpperInvariant();
        if (clean.Length == 8) clean = clean[2..];
        if (clean.Length != 6) return;
        string normalized = "#" + clean;

        // Avoid duplicating an already saved exact color
        if (CustomColorSlots.Any(s => string.Equals(s, normalized, StringComparison.OrdinalIgnoreCase)))
            return;

        int emptyIdx = CustomColorSlots.FindIndex(string.IsNullOrWhiteSpace);
        if (emptyIdx >= 0)
        {
            CustomColorSlots[emptyIdx] = normalized;
            return;
        }

        // All 5 slots full -> FIFO overwrite oldest slot
        CustomColorSlots[CustomColorSlotCursor] = normalized;
        CustomColorSlotCursor = (CustomColorSlotCursor + 1) % 5;
    }
}

public sealed class CustomLyricsSourceConfig
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string UrlTemplate { get; set; } = string.Empty;
    public string Format { get; set; } = "auto"; // "auto" | "ttml" | "lrc" | "json"
    public string JsonLyricPath { get; set; } = string.Empty;
    public string JsonTranslationPath { get; set; } = string.Empty;
    public string JsonRomajiPath { get; set; } = string.Empty;
    public Dictionary<string, string> Headers { get; set; } = new();
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 100;
}

public sealed class ManualOverrideRef
{
    public string Source { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public bool TranslationOnly { get; set; }
}

/// <summary>
/// Per-(lyricsSource | audioOutputDevice) EMA learning state for cross-track delay calibration.
/// Persisted in config.json (auto-backed up & cleared on Reset All Settings).
/// </summary>
public sealed class DelayLearningBucket
{
    public double BiasMs { get; set; } = 0.0;
    public int SampleCount { get; set; } = 0;
    public int ConfirmedAccurateCount { get; set; } = 0;
    public int CorrectionCount { get; set; } = 0;
    public double ConfidenceFloor { get; set; } = 1.75;
    public long LastUpdatedUnixMs { get; set; } = 0;
}
