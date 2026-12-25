namespace AppleMusicLyrics.Models;

public sealed class AppConfig
{
    public int ConfigVersion { get; set; } = 3;

    // Layout: "dock-left" | "dock-right" | "floating"
    public string LayoutMode { get; set; } = "dock-right";

    // Auto-computed side of current monitor ("left" | "right") for mirrored main/sub lyric alignment
    public string ScreenSide { get; set; } = "right";

    // Dock width as percentage of monitor width (18 - 35, default 24)
    public double DockWidthPercent { get; set; } = 24.0;

    // Floating window geometry & monitor/DPI memory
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

    // Backdrop style (5 TranslucentTB-inspired states):
    // "normal" | "clear" | "opaque" | "blur" | "acrylic"
    public string BackdropStyle { get; set; } = "normal";

    // ARGB tint color per mode (e.g. "#CC18181C")
    public string NormalColor { get; set; } = "#CC18181C";
    public string ClearColor { get; set; } = "#00000000";
    public string OpaqueColor { get; set; } = "#FF18181C";
    public string BlurColor { get; set; } = "#5518181E";
    public string AcrylicColor { get; set; } = "#781A1A22";

    // v1.1: Main window strictly enforces sharp square corners (0px)
    public int CornerRadius { get; set; } = 0;

    // Visual tuning
    public double TextShadowIntensity { get; set; } = 0.75; // 0.0 - 1.5
    public int FontSize { get; set; } = 26;                // 16 - 42 px

    // v1.1 Dual Animation Mode:
    // "fluid"  = Apple Music 流体动效 (AMLL word gradient, glow, depth blur, spring scroll)
    // "smooth" = 正常平稳切换 (低负载无跳动、无模糊、无弹簧弹跳)
    public string AnimationMode { get; set; } = "fluid";

    public bool EnableBlurDepth { get; set; } = true;
    public bool EnableSpring { get; set; } = true;
    public bool EnableScale { get; set; } = true;
    // "auto" mirrors by ScreenSide (left half -> main left / sub right; right half -> main right / sub left)
    public string TextAlign { get; set; } = "auto";        // "auto" | "left" | "center" | "right"

    // Lyrics display toggles
    public bool ShowRomaji { get; set; } = true;
    public bool ShowTranslation { get; set; } = true;
    public bool AutoRomajiFallback { get; set; } = true;
    public bool EnableOnlineComplement { get; set; } = true;

    // v1.2 Timing offset (ms): AppleMusicClock now natively compensates the ~1500ms floor+pipeline lag,
    // so user-facing GlobalOffsetMs cleanly defaults to 0ms.
    public int GlobalOffsetMs { get; set; } = 0;
    public Dictionary<string, int> SongOffsetsMs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    // Remembered manual lyric overrides keyed by normalized "title|artist"
    public Dictionary<string, ManualOverrideRef> ManualOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string GetActiveArgb() => BackdropStyle switch
    {
        "clear" => ClearColor,
        "opaque" => OpaqueColor,
        "blur" => BlurColor,
        "acrylic" => AcrylicColor,
        _ => NormalColor
    };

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
}

public sealed class ManualOverrideRef
{
    public string Source { get; set; } = string.Empty;
    public string Id { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Artist { get; set; }
    public bool TranslationOnly { get; set; }
}
