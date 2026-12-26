using AppleMusicLyrics.Services;
using AppleMusicLyrics.UI;

namespace AppleMusicLyrics;

internal static class Program
{
    private static Mutex? _singleInstanceMutex;

    [STAThread]
    private static void Main()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => AppLogger.LogCrash("UIThread", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => AppLogger.LogCrash("AppDomain", e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            AppLogger.LogCrash("UnobservedTask", e.Exception);
            e.SetObserved();
        };

        AppLogger.Log($"AppleMusicLyrics v{AppLogger.AppVersion} starting...");

        _singleInstanceMutex = new Mutex(true, "Local\\AppleMusicDesktopLyrics_SingleInstance_v1", out bool createdNew);
        if (!createdNew)
        {
            AppLogger.Log("Single instance mutex already held; exiting.");
            return;
        }

        try
        {
            ApplicationConfiguration.Initialize();

            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(3),
                UseProxy = true,
                Proxy = HttpClient.DefaultProxy
            };
            using var http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");

            var configStore = new ConfigStore();
            var smtc = new SmtcMediaService();
            var cacheService = new AppleMusicCacheService(http);
            var appleApi = new AppleMusicApiService(http);
            var onlineService = new OnlineLyricsService(http);
            var pipeline = new LyricsPipelineService(cacheService, appleApi, onlineService, configStore);
            var autoCalibrator = new AudioLatencyAutoCalibrator();
            var updateService = new UpdateService(http);

            using var form = new LyricsHostForm(configStore, smtc, cacheService, appleApi, pipeline, autoCalibrator, updateService);
            Application.Run(form);
            AppLogger.Log("Application exited cleanly.");
        }
        catch (Exception ex)
        {
            AppLogger.LogCrash("Main.Fatal", ex);
        }
        finally
        {
            try { _singleInstanceMutex.ReleaseMutex(); } catch { }
            _singleInstanceMutex.Dispose();
        }
    }
}
