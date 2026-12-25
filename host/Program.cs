using AppleMusicLyrics.Services;
using AppleMusicLyrics.UI;

namespace AppleMusicLyrics;

internal static class Program
{
    private static Mutex? _singleInstanceMutex;

    [STAThread]
    private static void Main()
    {
        var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppleMusicLyrics");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, "app.log");
        void Log(string msg)
        {
            try { File.AppendAllText(logPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}{Environment.NewLine}"); } catch { }
        }

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log($"THREAD_EX: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log($"UNHANDLED_EX: {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) => { Log($"TASK_EX: {e.Exception}"); e.SetObserved(); };

        Log("Main starting...");

        _singleInstanceMutex = new Mutex(true, "Local\\AppleMusicDesktopLyrics_SingleInstance_v1", out bool createdNew);
        if (!createdNew)
        {
            Log("Single instance mutex already held; exiting.");
            return;
        }

        try
        {
            ApplicationConfiguration.Initialize();

            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All
            };
            var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(10)
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");

            var configStore = new ConfigStore();
            var smtc = new SmtcMediaService();
            var cacheService = new AppleMusicCacheService(http);
            var onlineService = new OnlineLyricsService(http);
            var pipeline = new LyricsPipelineService(cacheService, onlineService, configStore);

            Log("Creating LyricsHostForm...");
            using var form = new LyricsHostForm(configStore, smtc, cacheService, pipeline);
            Log("Running Application.Run...");
            Application.Run(form);
            Log("Application.Run exited normally.");
        }
        catch (Exception ex)
        {
            Log($"FATAL: {ex}");
        }
        finally
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
        }
    }
}
