using System.Text.Json;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _configPath;
    private readonly object _lock = new();

    public AppConfig Current { get; private set; }

    public ConfigStore()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AppleMusicLyrics"
        );
        Directory.CreateDirectory(dir);
        _configPath = Path.Combine(dir, "config.json");
        Current = LoadInternal();
    }

    private AppConfig LoadInternal()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var raw = File.ReadAllText(_configPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(raw, JsonOpts);
                if (cfg is not null)
                {
                    bool migrated = false;
                    if (cfg.ConfigVersion < 3)
                    {
                        cfg.ConfigVersion = 3;
                        // v1.2 AppleMusicClock natively calibrates the ~1500ms SMTC lag; reset old manual workarounds to 0ms
                        cfg.GlobalOffsetMs = 0;
                        cfg.SongOffsetsMs?.Clear();
                        cfg.CornerRadius = 0;
                        if (string.IsNullOrWhiteSpace(cfg.AnimationMode)) cfg.AnimationMode = "fluid";
                        // Upgrade default alignment to automatic screen-side mirror alignment
                        cfg.TextAlign = "auto";
                        migrated = true;
                    }

                    cfg.CornerRadius = 0;
                    cfg.DockWidthPercent = Math.Clamp(cfg.DockWidthPercent, 18.0, 35.0);
                    cfg.FontSize = Math.Clamp(cfg.FontSize, 16, 42);
                    cfg.TextShadowIntensity = Math.Clamp(cfg.TextShadowIntensity, 0.0, 1.5);
                    if (cfg.AnimationMode != "fluid" && cfg.AnimationMode != "smooth")
                        cfg.AnimationMode = "fluid";
                    if (cfg.TextAlign != "auto" && cfg.TextAlign != "left" && cfg.TextAlign != "center" && cfg.TextAlign != "right")
                        cfg.TextAlign = "auto";
                    cfg.ScreenSide = cfg.LayoutMode == "dock-left" ? "left" : "right";
                    cfg.SongOffsetsMs ??= new(StringComparer.OrdinalIgnoreCase);
                    cfg.ManualOverrides ??= new(StringComparer.OrdinalIgnoreCase);

                    if (migrated)
                    {
                        try { File.WriteAllText(_configPath, JsonSerializer.Serialize(cfg, JsonOpts)); } catch { }
                    }
                    return cfg;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config
        }
        return new AppConfig();
    }

    public void Save()
    {
        lock (_lock)
        {
            try
            {
                var tmp = _configPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, JsonOpts));
                File.Move(tmp, _configPath, true);
            }
            catch
            {
                // Ignore transient file lock issues
            }
        }
    }

    public string SerializeCurrent() => JsonSerializer.Serialize(Current, JsonOpts);
}
