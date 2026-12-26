namespace AppleMusicLyrics.Services;

/// <summary>
/// Thread-safe diagnostic & crash logger writing to %APPDATA%\AppleMusicLyrics\logs\.
/// Never throws even if disk is unavailable or locked.
/// </summary>
public static class AppLogger
{
    private static readonly object LockObj = new();
    private static readonly string LogsDir;
    private static readonly string AppLogPath;

    static AppLogger()
    {
        LogsDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "AppleMusicLyrics",
            "logs"
        );
        AppLogPath = Path.Combine(LogsDir, "app.log");
        try { Directory.CreateDirectory(LogsDir); } catch { }
    }

    public static string LogsDirectory => LogsDir;

    public static void Log(string message)
    {
        lock (LockObj)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                // Simple size cap (~1 MB) so logs never bloat disk over months
                if (File.Exists(AppLogPath) && new FileInfo(AppLogPath).Length > 1024 * 1024)
                {
                    var prev = Path.Combine(LogsDir, "app.prev.log");
                    File.Move(AppLogPath, prev, overwrite: true);
                }
                File.AppendAllText(AppLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
            catch { }
        }
    }

    public static void LogCrash(string source, object? exceptionOrMessage)
    {
        lock (LockObj)
        {
            try
            {
                Directory.CreateDirectory(LogsDir);
                string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
                string crashFile = Path.Combine(LogsDir, $"crash-{stamp}.log");
                string body = $"Timestamp: {DateTime.Now:O}{Environment.NewLine}" +
                              $"Source: {source}{Environment.NewLine}" +
                              $"OS: {Environment.OSVersion}{Environment.NewLine}" +
                              $"Detail:{Environment.NewLine}{exceptionOrMessage}{Environment.NewLine}";
                File.WriteAllText(crashFile, body);
                File.AppendAllText(AppLogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] CRASH({source}): {exceptionOrMessage}{Environment.NewLine}");

                // Keep at most 15 crash logs
                var old = Directory.EnumerateFiles(LogsDir, "crash-*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .Skip(15)
                    .ToList();
                foreach (var f in old)
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }
    }
}
