using System.Text.Json;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.Services;

/// <summary>
/// v1.2 ConfigStore with atomic writes, 5-file rolling auto-backups, startup corruption self-recovery,
/// export/import support, and safe factory reset.
/// </summary>
public sealed class ConfigStore
{
    private const int MaxRollingBackups = 5;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _appDir;
    private readonly string _configPath;
    private readonly string _backupsDir;
    private readonly object _lock = new();
    private DateTime _lastAutoBackupUtc = DateTime.MinValue;

    public AppConfig Current { get; private set; }
    public string AppDataDirectory => _appDir;
    public string BackupsDirectory => _backupsDir;

    public ConfigStore()
    {
        _appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AppleMusicLyrics"
        );
        _backupsDir = Path.Combine(_appDir, "backups");
        Directory.CreateDirectory(_appDir);
        Directory.CreateDirectory(_backupsDir);
        _configPath = Path.Combine(_appDir, "config.json");
        Current = LoadInternal();
    }

    private AppConfig LoadInternal()
    {
        // 1. Try primary config.json
        var primary = TryReadAndValidate(_configPath);
        if (primary is not null)
        {
            return NormalizeAndMigrate(primary, persistIfMigrated: true);
        }

        // 2. Primary missing or corrupted -> silently recover from newest valid rolling backup
        if (File.Exists(_configPath))
        {
            AppLogger.Log("WARN: Primary config.json corrupted or unreadable; scanning rolling backups...");
        }

        var recovered = TryRecoverFromBackups();
        if (recovered is not null)
        {
            AppLogger.Log("INFO: Recovered configuration cleanly from rolling backup.");
            var normalized = NormalizeAndMigrate(recovered, persistIfMigrated: false);
            WriteAtomicInternal(normalized);
            return normalized;
        }

        var fresh = new AppConfig();
        fresh.EnsureColorSlotsNormalized();
        return fresh;
    }

    private static AppConfig? TryReadAndValidate(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var raw = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return JsonSerializer.Deserialize<AppConfig>(raw, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    private AppConfig? TryRecoverFromBackups()
    {
        try
        {
            if (!Directory.Exists(_backupsDir)) return null;
            var files = Directory.EnumerateFiles(_backupsDir, "*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
            foreach (var f in files)
            {
                var cfg = TryReadAndValidate(f);
                if (cfg is not null) return cfg;
            }
        }
        catch { }
        return null;
    }

    private AppConfig NormalizeAndMigrate(AppConfig cfg, bool persistIfMigrated)
    {
        bool migrated = false;
        if (cfg.ConfigVersion < 3)
        {
            cfg.ConfigVersion = 3;
            cfg.GlobalOffsetMs = 0;
            cfg.SongOffsetsMs?.Clear();
            cfg.CornerRadius = 0;
            if (string.IsNullOrWhiteSpace(cfg.AnimationMode)) cfg.AnimationMode = "fluid";
            cfg.TextAlign = "auto";
            migrated = true;
        }

        if (cfg.ConfigVersion < 6)
        {
            cfg.ConfigVersion = 6;
            // v1.2.1 clock calibration adjusted +300ms (-0.75s -> -0.45s); reset old manual global offset to 0ms
            cfg.GlobalOffsetMs = 0;
            if (string.Equals(cfg.BlurColor, "#5518181E", StringComparison.OrdinalIgnoreCase))
                cfg.BlurColor = "#2418181E";
            migrated = true;
        }

        if (cfg.ConfigVersion < 8)
        {
            cfg.ConfigVersion = 8;
            // v1.6.1 Req #2: Factory default source order is AMLL word-by-word -> Apple official -> others
            if (string.IsNullOrWhiteSpace(cfg.DefaultLyricsSource)
                || string.Equals(cfg.DefaultLyricsSource, "apple-api", StringComparison.OrdinalIgnoreCase))
            {
                cfg.DefaultLyricsSource = "amll-db";
            }
            migrated = true;
        }

        cfg.CornerRadius = 0;
        cfg.DockWidthPercent = Math.Clamp(cfg.DockWidthPercent, 18.0, 50.0);
        cfg.FloatingWidth = Math.Max(260, cfg.FloatingWidth);
        cfg.FloatingHeight = Math.Max(240, cfg.FloatingHeight);
        cfg.FontSize = Math.Clamp(cfg.FontSize, 16, 42);
        cfg.TextShadowIntensity = Math.Clamp(cfg.TextShadowIntensity, 0.0, 1.5);
        cfg.BlurStrength = Math.Clamp(cfg.BlurStrength, 0, 100);
        cfg.GlobalOffsetMs = Math.Clamp(cfg.GlobalOffsetMs, -3000, 3000);
        cfg.CustomLyricsSources ??= new List<CustomLyricsSourceConfig>();
        bool isValidCustomSource = !string.IsNullOrWhiteSpace(cfg.DefaultLyricsSource)
            && cfg.CustomLyricsSources.Any(s => string.Equals(s.Id, cfg.DefaultLyricsSource, StringComparison.OrdinalIgnoreCase));
        if (cfg.DefaultLyricsSource is not ("amll-db" or "apple-api" or "netease" or "qq" or "lrclib") && !isValidCustomSource)
            cfg.DefaultLyricsSource = "amll-db";
        if (cfg.AnimationMode != "fluid" && cfg.AnimationMode != "smooth")
            cfg.AnimationMode = "fluid";
        if (cfg.FrameRateMode != 60 && cfg.FrameRateMode != 120)
            cfg.FrameRateMode = 60;
        if (cfg.TextAlign is not ("auto" or "mirror" or "left" or "center" or "right"))
            cfg.TextAlign = "auto";
        if (cfg.BackdropStyle is not ("normal" or "clear" or "opaque" or "blur" or "acrylic"))
            cfg.BackdropStyle = "normal";
        cfg.ScreenSide = cfg.LayoutMode == "dock-left" ? "left" : "right";
        cfg.SongOffsetsMs ??= new(StringComparer.OrdinalIgnoreCase);
        cfg.ManualOverrides ??= new(StringComparer.OrdinalIgnoreCase);
        cfg.DelayLearningModel ??= new(StringComparer.OrdinalIgnoreCase);
        cfg.EnsureColorSlotsNormalized();

        if (migrated && persistIfMigrated)
        {
            WriteAtomicInternal(cfg);
        }

        return cfg;
    }

    public void Save(bool createRollingBackup = true)
    {
        lock (_lock)
        {
            try
            {
                Current.EnsureColorSlotsNormalized();
                // Create rolling backup of previous valid config (throttled to avoid spamming during slider drag)
                if (createRollingBackup && File.Exists(_configPath) && (DateTime.UtcNow - _lastAutoBackupUtc).TotalSeconds >= 2.0)
                {
                    CreateBackupSnapshotCore("auto");
                    _lastAutoBackupUtc = DateTime.UtcNow;
                }
                WriteAtomicInternal(Current);
            }
            catch (Exception ex)
            {
                AppLogger.Log($"ConfigStore.Save failed: {ex.Message}");
            }
        }
    }

    public void CreateBackupSnapshot(string tag)
    {
        lock (_lock)
        {
            CreateBackupSnapshotCore(tag);
        }
    }

    private void CreateBackupSnapshotCore(string tag)
    {
        try
        {
            Directory.CreateDirectory(_backupsDir);
            string content = File.Exists(_configPath)
                ? File.ReadAllText(_configPath)
                : JsonSerializer.Serialize(Current, JsonOpts);
            if (string.IsNullOrWhiteSpace(content)) return;

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
            string safeTag = string.Concat(tag.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
            if (string.IsNullOrWhiteSpace(safeTag)) safeTag = "auto";
            string dest = Path.Combine(_backupsDir, $"config-{stamp}-{safeTag}.json");
            File.WriteAllText(dest, content);

            // Enforce rolling window: retain newest 5 backups
            var all = Directory.EnumerateFiles(_backupsDir, "*.json")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .ToList();
            for (int i = MaxRollingBackups; i < all.Count; i++)
            {
                try { File.Delete(all[i]); } catch { }
            }
        }
        catch { }
    }

    public int GetBackupCount()
    {
        try
        {
            if (!Directory.Exists(_backupsDir)) return 0;
            return Directory.EnumerateFiles(_backupsDir, "*.json").Count();
        }
        catch { return 0; }
    }

    public void ResetToDefaults(bool preserveHasTokenFlag, string systemAccentHex, string appleStorefront = "")
    {
        lock (_lock)
        {
            // Always take an automatic safety snapshot before factory reset!
            CreateBackupSnapshotCore("pre-reset");
            var fresh = new AppConfig
            {
                HasAppleMusicToken = preserveHasTokenFlag,
                AppleStorefront = appleStorefront,
                SystemAccentHex = systemAccentHex
            };
            fresh.EnsureColorSlotsNormalized();
            Current = fresh;
            WriteAtomicInternal(Current);
        }
    }

    public bool ExportToFile(string filePath)
    {
        lock (_lock)
        {
            try
            {
                // Export clean JSON without runtime secret indicators
                var json = JsonSerializer.Serialize(Current, JsonOpts);
                File.WriteAllText(filePath, json);
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"ExportToFile failed: {ex.Message}");
                return false;
            }
        }
    }

    public bool ImportFromFile(string filePath, bool preserveHasTokenFlag, string systemAccentHex)
    {
        lock (_lock)
        {
            try
            {
                var imported = TryReadAndValidate(filePath);
                if (imported is null) return false;

                CreateBackupSnapshotCore("pre-import");
                var normalized = NormalizeAndMigrate(imported, persistIfMigrated: false);
                normalized.HasAppleMusicToken = preserveHasTokenFlag;
                normalized.SystemAccentHex = systemAccentHex;
                Current = normalized;
                WriteAtomicInternal(Current);
                return true;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"ImportFromFile failed: {ex.Message}");
                return false;
            }
        }
    }

    private void WriteAtomicInternal(AppConfig cfg)
    {
        Directory.CreateDirectory(_appDir);
        var tmp = _configPath + ".tmp";
        var json = JsonSerializer.Serialize(cfg, JsonOpts);
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var sw = new StreamWriter(fs))
        {
            sw.Write(json);
            sw.Flush();
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, _configPath, overwrite: true);
    }

    public string SerializeCurrent() => JsonSerializer.Serialize(Current, JsonOpts);
}
