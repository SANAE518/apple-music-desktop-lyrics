using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AppleMusicLyrics.Services;

public sealed record CrashReportInfo(string FileName, string FullPath, string Timestamp, string Source);

/// <summary>
/// v1.5 Thread-safe diagnostic & sanitized crash logger writing to %APPDATA%\AppleMusicLyrics\logs\.
///   - Automatically redacts media-user-token, Authorization Bearer JWTs, and Cookie values before writing.
///   - Writes structured crash_YYYYMMDD_HHMMSS.log files and tracks a pending-crash sentinel so hard
///     backend crashes trigger the friendly crash dialog on next launch without repeating after dismissal.
///   - Supports one-click Explorer reveal (`explorer /select,<path>`).
/// </summary>
public static partial class AppLogger
{
    private static readonly object LockObj = new();
    private static readonly string LogsDir;
    private static readonly string AppLogPath;
    private static readonly string PendingCrashMarkerPath;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    static AppLogger()
    {
        LogsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AppleMusicLyrics",
            "logs"
        );
        AppLogPath = Path.Combine(LogsDir, "app.log");
        PendingCrashMarkerPath = Path.Combine(LogsDir, ".pending-crash.json");
        try { Directory.CreateDirectory(LogsDir); } catch { }
    }

    public static string LogsDirectory => LogsDir;

    public static string AppVersion
    {
        get
        {
            var ver = Assembly.GetExecutingAssembly().GetName().Version;
            return ver is not null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.6.1";
        }
    }

    /// <summary>
    /// Reads the concise in-app release summary embedded for the Settings -> About -> What's New dialog
    /// (new feature titles only, fixes collapsed to "修复了部分bug", visual/animation tweaks collapsed to "优化了部分显示效果").
    /// </summary>
    public static string ReadEmbeddedBriefChangelog()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("AppleMusicLyrics.CHANGELOG.brief.md");
            if (stream is not null)
            {
                using var sr = new StreamReader(stream, System.Text.Encoding.UTF8);
                var txt = sr.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(txt)) return txt;
            }
        }
        catch { }

        try
        {
            string[] candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "Assets", "CHANGELOG.brief.md"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Assets", "CHANGELOG.brief.md")),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "host", "Assets", "CHANGELOG.brief.md"))
            ];
            foreach (var p in candidates)
            {
                if (File.Exists(p))
                {
                    var txt = File.ReadAllText(p, System.Text.Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(txt)) return txt;
                }
            }
        }
        catch { }

        return ReadEmbeddedDetailedChangelog();
    }

    /// <summary>
    /// Reads the full detailed CHANGELOG.md (identical to GitHub) embedded in the executable.
    /// </summary>
    public static string ReadEmbeddedDetailedChangelog()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("AppleMusicLyrics.CHANGELOG.md");
            if (stream is not null)
            {
                using var sr = new StreamReader(stream, System.Text.Encoding.UTF8);
                var txt = sr.ReadToEnd();
                if (!string.IsNullOrWhiteSpace(txt)) return txt;
            }
        }
        catch { }

        try
        {
            string[] candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "CHANGELOG.md"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "CHANGELOG.md")),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "CHANGELOG.md"))
            ];
            foreach (var p in candidates)
            {
                if (File.Exists(p))
                {
                    var txt = File.ReadAllText(p, System.Text.Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(txt)) return txt;
                }
            }
        }
        catch { }

        return string.Empty;
    }

    public static string ReadEmbeddedChangelog() => ReadEmbeddedDetailedChangelog();

    /// <summary>
    /// Materializes the full GitHub-identical CHANGELOG.md into a UTF-8 BOM Windows CRLF `.txt` file
    /// under %APPDATA%\AppleMusicLyrics\ and opens it with the user's default text viewer (e.g. Notepad).
    /// </summary>
    public static string? OpenDetailedChangelogTxt()
    {
        try
        {
            string fullText = ReadEmbeddedDetailedChangelog();
            if (string.IsNullOrWhiteSpace(fullText))
                fullText = $"Apple Music 桌面歌词 v{AppVersion} 详细更新内容暂不可用，请访问 GitHub Releases 查看。";

            string normalized = fullText.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
            string appDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "AppleMusicLyrics"
            );
            Directory.CreateDirectory(appDir);
            string txtPath = Path.Combine(appDir, $"AppleMusicLyrics_v{AppVersion}_详细更新内容.txt");
            File.WriteAllText(txtPath, normalized, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

            Process.Start(new ProcessStartInfo
            {
                FileName = txtPath,
                UseShellExecute = true
            });
            return txtPath;
        }
        catch (Exception ex)
        {
            Log($"OpenDetailedChangelogTxt failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Strips personal credentials (media-user-token, Bearer JWTs, Cookie headers) before any log hits disk.
    /// </summary>
    public static string SanitizeSensitiveData(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        string s = raw;
        s = BearerTokenRegex().Replace(s, "$1[REDACTED]");
        s = MediaUserTokenHeaderRegex().Replace(s, "$1[REDACTED]");
        s = MediaUserTokenJsonRegex().Replace(s, "$1[REDACTED]$3");
        s = CookieHeaderRegex().Replace(s, "$1[REDACTED]");
        s = RawJwtRegex().Replace(s, "[REDACTED_JWT]");
        return s;
    }

    public static void Log(string message)
    {
        lock (LockObj)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                if (File.Exists(AppLogPath) && new FileInfo(AppLogPath).Length > 1024 * 1024)
                {
                    var prev = Path.Combine(LogsDir, "app.prev.log");
                    File.Move(AppLogPath, prev, overwrite: true);
                }
                string clean = SanitizeSensitiveData(message);
                File.AppendAllText(AppLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {clean}{Environment.NewLine}");
            }
            catch { }
        }
    }

    /// <summary>
    /// Writes a sanitized structured crash report (`crash_YYYYMMDD_HHMMSS.log`) and optionally records a
    /// pending crash marker for next-launch user notification.
    /// </summary>
    public static CrashReportInfo? LogCrash(
        string source,
        object? exceptionOrMessage,
        bool markPendingNotice = true,
        string? runtimeStateSummary = null)
    {
        lock (LockObj)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                DateTime now = DateTime.Now;
                string baseName = $"crash_{now:yyyyMMdd_HHmmss}.log";
                string crashFile = Path.Combine(LogsDir, baseName);
                int suffix = 1;
                while (File.Exists(crashFile) && suffix < 100)
                {
                    baseName = $"crash_{now:yyyyMMdd_HHmmss}_{suffix}.log";
                    crashFile = Path.Combine(LogsDir, baseName);
                    suffix++;
                }

                string sanitizedDetail = SanitizeSensitiveData(exceptionOrMessage?.ToString() ?? "(empty)");
                string sanitizedState = SanitizeSensitiveData(runtimeStateSummary ?? string.Empty);

                string body =
                    $"=== Apple Music 桌面歌词 崩溃报告 ==={Environment.NewLine}" +
                    $"Version: v{AppVersion}{Environment.NewLine}" +
                    $"Timestamp: {now:O}{Environment.NewLine}" +
                    $"OS: {Environment.OSVersion} (64bit={Environment.Is64BitOperatingSystem}){Environment.NewLine}" +
                    $"Runtime: .NET {Environment.Version}{Environment.NewLine}" +
                    $"Source: {source}{Environment.NewLine}" +
                    (string.IsNullOrWhiteSpace(sanitizedState)
                        ? string.Empty
                        : $"RuntimeState: {sanitizedState}{Environment.NewLine}") +
                    $"Detail:{Environment.NewLine}{sanitizedDetail}{Environment.NewLine}";

                File.WriteAllText(crashFile, body);
                File.AppendAllText(
                    AppLogPath,
                    $"[{now:yyyy-MM-dd HH:mm:ss.fff}] CRASH({source}) -> {baseName}: {sanitizedDetail}{Environment.NewLine}"
                );

                var info = new CrashReportInfo(baseName, crashFile, now.ToString("O"), source);

                if (markPendingNotice)
                {
                    try
                    {
                        File.WriteAllText(PendingCrashMarkerPath, JsonSerializer.Serialize(info, JsonOpts));
                    }
                    catch { }
                }

                // Retain at most 20 crash logs
                var old = Directory.EnumerateFiles(LogsDir, "crash*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Skip(20)
                    .ToList();
                foreach (var f in old)
                {
                    try { File.Delete(f); } catch { }
                }

                return info;
            }
            catch
            {
                return null;
            }
        }
    }

    public static CrashReportInfo? TryReadPendingCrashReport()
    {
        lock (LockObj)
        {
            try
            {
                if (!File.Exists(PendingCrashMarkerPath)) return null;
                var info = JsonSerializer.Deserialize<CrashReportInfo>(File.ReadAllText(PendingCrashMarkerPath), JsonOpts);
                if (info is null || string.IsNullOrWhiteSpace(info.FileName)) return null;
                string resolved = !string.IsNullOrWhiteSpace(info.FullPath) && File.Exists(info.FullPath)
                    ? info.FullPath
                    : Path.Combine(LogsDir, info.FileName);
                return File.Exists(resolved) ? info with { FullPath = resolved } : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public static void ClearPendingCrashReport()
    {
        lock (LockObj)
        {
            try
            {
                if (File.Exists(PendingCrashMarkerPath))
                    File.Delete(PendingCrashMarkerPath);
            }
            catch { }
        }
    }

    /// <summary>
    /// Opens Windows Explorer to the logs directory, highlighting the specific crash log file when provided.
    /// </summary>
    public static void OpenLogsFolderAndSelect(string? fileNameOrPath = null)
    {
        try
        {
            Directory.CreateDirectory(LogsDir);
            string? targetPath = null;
            if (!string.IsNullOrWhiteSpace(fileNameOrPath))
            {
                string candidate = Path.IsPathRooted(fileNameOrPath)
                    ? fileNameOrPath
                    : Path.Combine(LogsDir, Path.GetFileName(fileNameOrPath));
                if (File.Exists(candidate))
                    targetPath = candidate;
            }

            if (!string.IsNullOrWhiteSpace(targetPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{targetPath}\"",
                    UseShellExecute = true
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{LogsDir}\"",
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            Log($"OpenLogsFolderAndSelect failed: {ex.Message}");
        }
    }

    [GeneratedRegex(@"(Authorization\s*[:=]\s*Bearer\s+)[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(Media-User-Token\s*[:=]\s*)([^\s;,""'}\]]+)", RegexOptions.IgnoreCase)]
    private static partial Regex MediaUserTokenHeaderRegex();

    [GeneratedRegex(@"([""']?(?:mediaUserToken|media-user-token|media_user_token)[""']?\s*[:=]\s*[""']?)([^""'\s;,}\]]+)([""']?)", RegexOptions.IgnoreCase)]
    private static partial Regex MediaUserTokenJsonRegex();

    [GeneratedRegex(@"(Cookie\s*[:=]\s*)([^\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex CookieHeaderRegex();

    [GeneratedRegex(@"eyJ[A-Za-z0-9_\-]{10,}\.eyJ[A-Za-z0-9_\-]{10,}\.[A-Za-z0-9_\-]{15,}")]
    private static partial Regex RawJwtRegex();
}
