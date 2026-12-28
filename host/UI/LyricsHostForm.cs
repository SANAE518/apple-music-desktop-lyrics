using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using AppleMusicLyrics.Models;
using AppleMusicLyrics.Native;
using AppleMusicLyrics.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AppleMusicLyrics.UI;

public sealed class LyricsHostForm : Form
{
    private const int ResizeBorderPx = 8;

    // v1.2/v1.3 (Section 2.1): Smooth slowed-down landing ease-out (540ms, cubic-bezier(0.16, 1, 0.3, 1))
    private const double SlideDurationMs = 540.0;

    // v1.5 (Section 2.1.1): Minimum 3-second splash + lyrics-ready readiness gate (7-second max cap)
    private const int SplashDurationMs = 3000;
    private const int SplashMaxWaitMs = 7000;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly ConfigStore _configStore;
    private readonly SmtcMediaService _smtc;
    private readonly AppleMusicCacheService _cacheService;
    private readonly AppleMusicApiService _appleApi;
    private readonly LyricsPipelineService _pipeline;
    private readonly AudioLatencyAutoCalibrator _autoCalibrator;
    private readonly UpdateService _updateService;
    private readonly TrayIconManager _tray;
    private readonly WebView2 _webView;
    private readonly TaskCompletionSource<bool> _lyricsReadyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly System.Windows.Forms.Timer _saveBoundsDebounce;
    private readonly System.Windows.Forms.Timer _configSaveDebounce;
    private readonly System.Windows.Forms.Timer _dwmThrottleTimer;
    private readonly System.Windows.Forms.Timer _taskbarWatchTimer;
    private readonly System.Windows.Forms.Timer _slideTimer;
    private readonly System.Diagnostics.Stopwatch _slideWatch = new();
    private DateTime _lastDwmApplyUtc = DateTime.MinValue;
    private bool _pendingDwmApply;
    private Win32Interop.MonitorDockMetrics _lastMonitorMetrics;
    private Rectangle _slideStartRect;
    private Rectangle _slideTargetRect;
    private int _slideMonCenterX;
    private string _slideTargetSide = "right";
    private bool _slideMidpointFlipped;

    private CoreWebView2Environment? _sharedWebEnv;
    private string? _resolvedWwwRoot;
    private string? _devUrl;
    private SettingsWindowForm? _settingsWindow;
    private AppleMusicLoginForm? _appleLoginWindow;
    private CrashReportWindowForm? _crashWindow;
    private SplashScreenForm? _splashForm;
    private bool _splashFinished;
    private bool _mainWindowModalActive;

    private bool _webReady;
    private bool _applyingLayout;
    private bool _cleanedUp;
    private long _trackRequestId;
    private CompositionBackdropController? _compositionBackdrop;
    private LyricDocumentDto? _currentLyrics;
    private string _resolvingSongKey = string.Empty;
    private volatile bool _isResolving;
    private CancellationTokenSource? _lyricsCts;
    private CancellationTokenSource? _searchCts;
    private Icon? _formIcon;

    public LyricsHostForm(
        ConfigStore configStore,
        SmtcMediaService smtc,
        AppleMusicCacheService cacheService,
        AppleMusicApiService appleApi,
        LyricsPipelineService pipeline,
        AudioLatencyAutoCalibrator autoCalibrator,
        UpdateService updateService)
    {
        _configStore = configStore;
        _smtc = smtc;
        _cacheService = cacheService;
        _appleApi = appleApi;
        _pipeline = pipeline;
        _autoCalibrator = autoCalibrator;
        _updateService = updateService;

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        // Start parked safely off-screen during 3-second Splash Screen instead of using Form.Opacity=0
        // (avoids WS_EX_LAYERED vs WS_EX_NOREDIRECTIONBITMAP conflicts while letting WebView2 measure real dimensions!)
        Location = new Point(-32000, -32000);
        // v1.2/v1.3 (Section 2.1): Minimum floating size 260x240px
        MinimumSize = new Size(260, 240);
        Text = "Apple Music 桌面歌词";

        _formIcon = TrayIconManager.LoadEmbeddedIcon("app.ico");
        if (_formIcon is not null) Icon = _formIcon;

        // Sync runtime metadata into config
        _configStore.Current.AutoStart = AutoStartHelper.IsEnabled();
        _configStore.Current.SystemAccentHex = Win32Interop.GetWindowsAccentColorHex();
        _configStore.Current.HasAppleMusicToken = _appleApi.HasUserToken;
        _configStore.Current.AppleStorefront = _appleApi.Storefront;

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.Transparent
        };
        Controls.Add(_webView);

        _saveBoundsDebounce = new System.Windows.Forms.Timer { Interval = 350 };
        _saveBoundsDebounce.Tick += (_, _) =>
        {
            _saveBoundsDebounce.Stop();
            SaveFloatingGeometry();
        };

        // v1.6 (P0 #2): Debounced disk persistence (350ms) so dragging sliders never blocks UI with disk I/O
        _configSaveDebounce = new System.Windows.Forms.Timer { Interval = 350 };
        _configSaveDebounce.Tick += (_, _) =>
        {
            _configSaveDebounce.Stop();
            if (!_cleanedUp && !IsDisposed) _configStore.Save();
        };

        // v1.6 (P0 #2): 100ms DWM throttle timer for smooth live slider previews without stutter
        _dwmThrottleTimer = new System.Windows.Forms.Timer { Interval = 100 };
        _dwmThrottleTimer.Tick += (_, _) =>
        {
            _dwmThrottleTimer.Stop();
            if (_pendingDwmApply && !_cleanedUp && !IsDisposed)
            {
                _pendingDwmApply = false;
                ApplyBackdropAndCornersImmediate(forceReapply: false);
            }
        };

        // v1.6 (P0 #5): 1.5s lightweight taskbar auto-hide / work-area watchdog fallback
        _taskbarWatchTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _taskbarWatchTimer.Tick += OnTaskbarWatchTick;

        _slideTimer = new System.Windows.Forms.Timer { Interval = 8 };
        _slideTimer.Tick += OnSlideAnimationTick;

        _tray = new TrayIconManager();
        WireTrayEvents();

        _smtc.SnapshotUpdated += OnSmtcSnapshotUpdated;
        _smtc.TrackChanged += OnSmtcTrackChanged;

        _autoCalibrator.StatusChanged += status => PostToAllFrontends("auto-calibration", status);
        _autoCalibrator.TrackOffsetCalibrated += OnTrackOffsetAutoCalibrated;
        _updateService.StateChanged += state => PostToAllFrontends("update-state", state);

        Load += OnFormLoad;
        Shown += OnFormShown;
        ResizeEnd += (_, _) => SaveFloatingGeometry();
        LocationChanged += (_, _) => ScheduleSaveFloatingGeometry();
        SizeChanged += (_, _) =>
        {
            ScheduleSaveFloatingGeometry();
            if (IsHandleCreated && !_applyingLayout)
            {
                PushWindowMetricsToFrontend();
            }
        };
        FormClosing += OnFormClosing;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Win32Interop.WS_EX_TOOLWINDOW | Win32Interop.WS_EX_NOREDIRECTIONBITMAP;
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (_compositionBackdrop is { IsActive: true })
            return;
        try
        {
            var hdc = e.Graphics.GetHdc();
            try
            {
                Win32Interop.PatBlt(hdc, 0, 0, ClientSize.Width, ClientSize.Height, Win32Interop.BLACKNESS);
            }
            finally
            {
                e.Graphics.ReleaseHdc(hdc);
            }
        }
        catch { }
    }

    private async void OnFormLoad(object? sender, EventArgs e)
    {
        var splashWatch = Stopwatch.StartNew();
        try
        {
            // v1.3 (Section 2.1.1): Show centered 3-second Splash Screen while initializing in parallel
            _splashForm = new SplashScreenForm();
            _splashForm.Show();

            // Attach Windows.UI.Composition continuous HostBackdrop GaussianBlur visual tree behind WebView2
            _compositionBackdrop = new CompositionBackdropController();
            if (_compositionBackdrop.TryAttach(Handle))
            {
                Win32Interop.InitializeCompositionHostFrame(Handle);
                _compositionBackdrop.SetHidden(true);
            }
            else
            {
                _compositionBackdrop.Dispose();
                _compositionBackdrop = null;
            }

            // Size the window to its exact target dimensions off-screen during splash so WebView2
            // pre-renders lyrics at true client width/height without flashing early on the desktop.
            ApplyLayoutGeometry(animate: false, keepOffScreen: true);
            Win32Interop.SetHighRefreshPowerPolicy(_configStore.Current.FrameRateMode == 120);
            // Keep main window non-interactive until splash completes
            Win32Interop.SetClickThrough(Handle, true);
            _tray.SyncState(_configStore.Current);

            _cacheService.StartWatchingCache(OnAppleCacheFileChanged);

            _splashForm.SetStatus("正在初始化桌面歌词引擎…");
            var smtcTask = _smtc.StartAsync();
            await InitWebViewAsync();

            _splashForm?.SetStatus("正在连接 Apple Music 媒体会话…");
            await smtcTask;

            // Pre-fetch current track lyrics during the splash readiness gate
            var initialSnap = _smtc.LastSnapshot;
            if (initialSnap.HasSession && !string.IsNullOrWhiteSpace(initialSnap.Title))
            {
                _splashForm?.SetStatus($"正在同步播放进度与歌词：{initialSnap.Title}");
                TriggerLyricsResolution(initialSnap, forceRefresh: false);
            }
            else
            {
                _splashForm?.SetStatus("启动就绪");
            }

            // v1.5 Readiness Gate (Section 2.1.1):
            // Show splash for at least 3s AND wait for frontend `lyrics-ready` (capped at 7s max)
            int minRemain = Math.Max(0, SplashDurationMs - (int)splashWatch.ElapsedMilliseconds);
            int maxRemain = Math.Max(minRemain, SplashMaxWaitMs - (int)splashWatch.ElapsedMilliseconds);
            var minDelayTask = minRemain > 0 ? Task.Delay(minRemain) : Task.CompletedTask;
            var readyOrCapTask = Task.WhenAny(_lyricsReadyTcs.Task, Task.Delay(maxRemain));
            await Task.WhenAll(minDelayTask, readyOrCapTask);

            if (IsDisposed || _cleanedUp) return;

            _splashFinished = true;
            ApplyWindowModes();
            if (_splashForm is not null && !_splashForm.IsDisposed)
            {
                var fadingSplash = _splashForm;
                _splashForm = null;
                await fadingSplash.FadeOutAndCloseAsync();
                fadingSplash.Dispose();
            }

            if (!IsDisposed && !_cleanedUp)
            {
                var revealSnap = await _smtc.ForceRefreshAsync();
                ApplyLayoutGeometry(animate: false, keepOffScreen: false);
                _compositionBackdrop?.SetHidden(false);
                ApplyBackdropAndCornersImmediate(forceReapply: true);
                SyncTopMostAndChildZOrder();
                ApplyEffectiveClickThrough();
                _taskbarWatchTimer.Start();

                // Sync freshest SMTC timestamp + resolved lyrics right at reveal, then force frontend re-measure & 50% snap
                PostToAllFrontends("playback", revealSnap);
                PushWindowMetricsToFrontend();
                if (_currentLyrics is { Lines.Count: > 0 }
                    && revealSnap.HasSession
                    && (string.IsNullOrWhiteSpace(revealSnap.SongKey)
                        || string.Equals(_currentLyrics.SongKey, revealSnap.SongKey, StringComparison.OrdinalIgnoreCase)))
                {
                    PostToFrontend("lyrics", _currentLyrics);
                }
                else if (revealSnap.HasSession && !string.IsNullOrWhiteSpace(revealSnap.Title)
                    && (!_isResolving || !string.Equals(_resolvingSongKey, revealSnap.SongKey, StringComparison.OrdinalIgnoreCase)))
                {
                    TriggerLyricsResolution(revealSnap, forceRefresh: false);
                }
                PostToFrontend("main-window-revealed", new { revealedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });

                // v1.5 Post-reveal silent SMTC self-calibration at 400ms & 1200ms (prevents cold-start blur/drift)
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(400);
                        if (!IsDisposed && !_cleanedUp)
                        {
                            var s1 = await _smtc.ForceRefreshAsync();
                            PostToAllFrontends("playback", s1);
                        }
                        await Task.Delay(800);
                        if (!IsDisposed && !_cleanedUp)
                        {
                            var s2 = await _smtc.ForceRefreshAsync();
                            PostToAllFrontends("playback", s2);
                        }
                    }
                    catch { }
                });

                // v1.6 (P0 #3): Open pending crash report in a dedicated non-click-through TopMost window
                // so buttons remain 100% clickable even when the main lyrics overlay is click-through locked!
                var pendingCrash = AppLogger.TryReadPendingCrashReport();
                if (pendingCrash is not null)
                {
                    ShowCrashReportWindow(pendingCrash);
                }

                // v1.5 Silent auto-update check ~4.5s after entering main view (never blocks startup)
                if (_configStore.Current.AutoCheckUpdates)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(4500);
                            if (!IsDisposed && !_cleanedUp && _configStore.Current.AutoCheckUpdates)
                            {
                                var res = await _updateService.CheckForUpdatesAsync(silent: true, CancellationToken.None);
                                if (res.Status == "available" && !string.IsNullOrWhiteSpace(res.LatestVersion))
                                {
                                    PostToAllFrontends("toast", new { message = $"发现新版本 v{res.LatestVersion}，可在设置 → 关于中一键更新" });
                                }
                            }
                        }
                        catch { }
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.LogCrash("LyricsHostForm.OnFormLoad", ex);
            _splashFinished = true;
            try
            {
                _splashForm?.Close();
                _splashForm?.Dispose();
                _splashForm = null;
            }
            catch { }
            if (!IsDisposed)
            {
                ApplyLayoutGeometry(animate: false, keepOffScreen: false);
                _compositionBackdrop?.SetHidden(false);
            }
        }
    }

    private void OnFormShown(object? sender, EventArgs e)
    {
        if (!_splashFinished) return;
        try
        {
            ApplyBackdropAndCorners();
            SyncTopMostAndChildZOrder();
            ApplyEffectiveClickThrough();
        }
        catch (Exception ex)
        {
            AppLogger.Log($"OnFormShown warning: {ex.Message}");
        }
    }

    private async Task InitWebViewAsync()
    {
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AppleMusicLyrics",
            "WebView2"
        );
        Directory.CreateDirectory(userDataFolder);

        // v1.6.1 (Fix #8): Prevent Chromium/WebView2 from throttling unfocused or click-through
        // rAF cadence down to 60Hz/low-FPS when 120Hz high-refresh mode is enabled.
        var envOptions = new CoreWebView2EnvironmentOptions
        {
            AdditionalBrowserArguments =
                "--disable-background-timer-throttling " +
                "--disable-renderer-backgrounding " +
                "--disable-backgrounding-occluded-windows " +
                "--disable-features=CalculateNativeWinOcclusion"
        };
        _sharedWebEnv = await CoreWebView2Environment.CreateAsync(null, userDataFolder, envOptions);
        await _webView.EnsureCoreWebView2Async(_sharedWebEnv);
        _webView.DefaultBackgroundColor = Color.Transparent;

        var core = _webView.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsZoomControlEnabled = false;

        core.WebMessageReceived += OnWebMessageReceived;

        _resolvedWwwRoot = ResolveOrExtractWwwRoot();
        _devUrl = Environment.GetEnvironmentVariable("AMLYRICS_DEV_URL");

        if (!string.IsNullOrWhiteSpace(_devUrl))
        {
            core.Navigate(_devUrl);
        }
        else if (!string.IsNullOrWhiteSpace(_resolvedWwwRoot) && File.Exists(Path.Combine(_resolvedWwwRoot, "index.html")))
        {
            core.SetVirtualHostNameToFolderMapping(
                "app.amlyrics.local",
                _resolvedWwwRoot,
                CoreWebView2HostResourceAccessKind.Allow
            );
            core.Navigate("https://app.amlyrics.local/index.html");
        }
        else
        {
            core.NavigateToString(
                "<html><body style='background:#18181c;color:#fff;font-family:Segoe UI;padding:24px'>" +
                "<h3>Frontend assets missing</h3><p>Run npm run build in frontend/ first.</p></body></html>"
            );
        }
    }

    /// <summary>
    /// Supports both loose `wwwroot/` next to the exe (dev/portable) AND embedded `wwwroot.zip`
    /// inside a true standalone single-file `.exe` (extracted automatically to %LOCALAPPDATA%).
    /// </summary>
    private static string? ResolveOrExtractWwwRoot()
    {
        var adjacent = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (Directory.Exists(adjacent) && File.Exists(Path.Combine(adjacent, "index.html")))
            return adjacent;

        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("wwwroot.zip", StringComparison.OrdinalIgnoreCase));
            if (resName is null) return null;

            var ver = asm.GetName().Version?.ToString() ?? "1.2.0";
            var exeStamp = File.Exists(Environment.ProcessPath)
                ? File.GetLastWriteTimeUtc(Environment.ProcessPath).Ticks.ToString()
                : ver;
            var targetDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AppleMusicLyrics",
                "wwwroot-cache",
                $"{ver}-{exeStamp}"
            );

            if (!File.Exists(Path.Combine(targetDir, "index.html")))
            {
                var tmpDir = targetDir + ".tmp";
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
                Directory.CreateDirectory(tmpDir);
                using var stream = asm.GetManifestResourceStream(resName)!;
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
                archive.ExtractToDirectory(tmpDir, overwriteFiles: true);
                if (Directory.Exists(targetDir)) Directory.Delete(targetDir, true);
                Directory.Move(tmpDir, targetDir);
            }
            return targetDir;
        }
        catch (Exception ex)
        {
            AppLogger.Log($"ResolveOrExtractWwwRoot failed: {ex.Message}");
            return null;
        }
    }

    // ==================== JS <-> C# BRIDGE (MULTI-WINDOW REAL-TIME SYNC) ====================

    private void PostToFrontend(string type, object? payload)
    {
        if (!_webReady || IsDisposed || _cleanedUp) return;
        string json;
        try
        {
            json = JsonSerializer.Serialize(new { type, payload }, JsonOpts);
        }
        catch { return; }

        void Send()
        {
            try
            {
                if (!IsDisposed && !_cleanedUp && _webView.CoreWebView2 is not null)
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch { }
        }

        try
        {
            if (InvokeRequired) BeginInvoke(Send);
            else Send();
        }
        catch { }
    }

    private void PostToAllFrontends(string type, object? payload)
    {
        if (IsDisposed || _cleanedUp) return;
        string json;
        try
        {
            json = JsonSerializer.Serialize(new { type, payload }, JsonOpts);
        }
        catch { return; }

        void Send()
        {
            try
            {
                if (_webReady && !IsDisposed && !_cleanedUp && _webView.CoreWebView2 is not null)
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch { }
            try
            {
                if (_settingsWindow is not null && !_settingsWindow.IsDisposed)
                    _settingsWindow.PostJson(json);
            }
            catch { }
        }

        try
        {
            if (InvokeRequired) BeginInvoke(Send);
            else Send();
        }
        catch { }
    }

    private void OpenOrFocusSettingsWindow()
    {
        if (IsDisposed || _cleanedUp) return;
        if (InvokeRequired)
        {
            BeginInvoke(OpenOrFocusSettingsWindow);
            return;
        }

        bool topMost = _configStore.Current.AlwaysOnTop;
        if (_settingsWindow is not null && !_settingsWindow.IsDisposed)
        {
            _settingsWindow.BringToForeground(Handle, topMost);
            PushFullStateToSettingsWindow();
            return;
        }

        _settingsWindow = new SettingsWindowForm(_sharedWebEnv, _resolvedWwwRoot, _devUrl);
        _settingsWindow.RawWebMessageReceived += json =>
        {
            if (!IsDisposed && !_cleanedUp)
                BeginInvoke(async () => await HandleWebMessageJsonAsync(json));
        };
        _settingsWindow.SettingsWebReady += PushFullStateToSettingsWindow;
        _settingsWindow.Shown += (_, _) => _settingsWindow?.SyncZOrderAbove(Handle, _configStore.Current.AlwaysOnTop);
        _settingsWindow.Activated += (_, _) => _settingsWindow?.SyncZOrderAbove(Handle, _configStore.Current.AlwaysOnTop);
        _settingsWindow.FormClosed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.BringToForeground(Handle, topMost);
    }

    private void ShowCrashReportWindow(CrashReportInfo report)
    {
        if (IsDisposed || _cleanedUp) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => ShowCrashReportWindow(report));
            return;
        }

        try
        {
            if (_crashWindow is { IsDisposed: false })
            {
                _crashWindow.Close();
                _crashWindow.Dispose();
                _crashWindow = null;
            }

            bool topMost = _configStore.Current.AlwaysOnTop;
            _crashWindow = new CrashReportWindowForm(report, topMost);
            _crashWindow.Shown += (_, _) =>
            {
                if (_crashWindow is { IsDisposed: false, IsHandleCreated: true })
                    Win32Interop.EnforceWindowAbove(_crashWindow.Handle, Handle, _configStore.Current.AlwaysOnTop, activate: true);
            };
            _crashWindow.Dismissed += () => PostToAllFrontends("pending-crash-report", null);
            _crashWindow.FormClosed += (_, _) => _crashWindow = null;
            _crashWindow.Show();
            if (_crashWindow.IsHandleCreated)
                Win32Interop.EnforceWindowAbove(_crashWindow.Handle, Handle, topMost, activate: true);
            _crashWindow.BringToFront();
            _crashWindow.Activate();
        }
        catch (Exception ex)
        {
            AppLogger.Log($"ShowCrashReportWindow fallback: {ex.Message}");
            PostToAllFrontends("pending-crash-report", report);
        }
    }

    private void PushFullStateToSettingsWindow()
    {
        if (_settingsWindow is null || _settingsWindow.IsDisposed) return;
        _configStore.Current.SystemAccentHex = Win32Interop.GetWindowsAccentColorHex();
        _configStore.Current.HasAppleMusicToken = _appleApi.HasUserToken;
        _configStore.Current.AppleStorefront = _appleApi.Storefront;
        try
        {
            _settingsWindow.PostJson(JsonSerializer.Serialize(new { type = "config", payload = _configStore.Current }, JsonOpts));
            _settingsWindow.PostJson(JsonSerializer.Serialize(new { type = "playback", payload = _smtc.LastSnapshot }, JsonOpts));
            _settingsWindow.PostJson(JsonSerializer.Serialize(new
            {
                type = "cache-stats",
                payload = new { cacheBytes = _pipeline.GetTotalCacheBytes(), backupCount = _configStore.GetBackupCount() }
            }, JsonOpts));
            _settingsWindow.PostJson(JsonSerializer.Serialize(new { type = "auto-calibration", payload = _autoCalibrator.LastStatus }, JsonOpts));
            _settingsWindow.PostJson(JsonSerializer.Serialize(new
            {
                type = "app-meta",
                payload = new
                {
                    version = AppLogger.AppVersion,
                    repoUrl = UpdateService.RepoUrl,
                    logsDir = AppLogger.LogsDirectory,
                    changelogMarkdown = AppLogger.ReadEmbeddedBriefChangelog()
                }
            }, JsonOpts));
            _settingsWindow.PostJson(JsonSerializer.Serialize(new { type = "update-state", payload = _updateService.LastResult }, JsonOpts));
            PushWindowMetricsToFrontend();
            var pendingCrash = AppLogger.TryReadPendingCrashReport();
            if (pendingCrash is not null)
            {
                _settingsWindow.PostJson(JsonSerializer.Serialize(new { type = "pending-crash-report", payload = pendingCrash }, JsonOpts));
            }
        }
        catch { }
    }

    private void OpenOrFocusAppleLoginWindow()
    {
        if (IsDisposed || _cleanedUp) return;
        if (InvokeRequired)
        {
            BeginInvoke(OpenOrFocusAppleLoginWindow);
            return;
        }

        bool topMost = _configStore.Current.AlwaysOnTop;
        if (_appleLoginWindow is not null && !_appleLoginWindow.IsDisposed)
        {
            _appleLoginWindow.BringToForeground(Handle, topMost);
            return;
        }

        // When currently logged out, force-clear any stale WebView2 Apple auth session so
        // reopening the login window never silently auto-logs back into the previous account.
        bool clearExistingSession = !_appleApi.HasUserToken;
        _appleLoginWindow = new AppleMusicLoginForm(clearExistingSession);
        _appleLoginWindow.Shown += (_, _) => _appleLoginWindow?.SyncZOrderAbove(Handle, _configStore.Current.AlwaysOnTop);
        _appleLoginWindow.Activated += (_, _) => _appleLoginWindow?.SyncZOrderAbove(Handle, _configStore.Current.AlwaysOnTop);
        _appleLoginWindow.TokenCaptured += (token, urlStorefront, capturedDevToken) =>
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    _appleApi.SetMediaUserToken(token, urlStorefront, capturedDevToken);
                    var (valid, sf, msg) = await _appleApi.VerifyTokenAndDetectStorefrontAsync(CancellationToken.None);
                    BeginInvoke(() =>
                    {
                        _configStore.Current.HasAppleMusicToken = _appleApi.HasUserToken;
                        _configStore.Current.AppleStorefront = !string.IsNullOrWhiteSpace(sf) ? sf : _appleApi.Storefront;
                        _configStore.Save(createRollingBackup: false);
                        PushConfigToFrontend();
                        string sfBadge = !string.IsNullOrWhiteSpace(_configStore.Current.AppleStorefront)
                            ? _configStore.Current.AppleStorefront.ToUpperInvariant()
                            : "自动";
                        PostToAllFrontends("toast", new
                        {
                            message = valid
                                ? $"Apple Music 登录成功（商店区：{sfBadge}），正在拉取官方歌词"
                                : $"凭证已保存（{msg}）"
                        });
                        if (_smtc.LastSnapshot.HasSession && !string.IsNullOrWhiteSpace(_smtc.LastSnapshot.Title))
                        {
                            _pipeline.InvalidateCache(_smtc.LastSnapshot.SongKey);
                            TriggerLyricsResolution(_smtc.LastSnapshot, forceRefresh: true);
                        }
                    });
                }
                catch (Exception ex)
                {
                    AppLogger.Log($"Apple login verification error: {ex.Message}");
                }
            });
        };
        _appleLoginWindow.FormClosed += (_, _) => _appleLoginWindow = null;
        _appleLoginWindow.Show();
        _appleLoginWindow.BringToForeground(Handle, topMost);
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        await HandleWebMessageJsonAsync(e.WebMessageAsJson);
    }

    private async Task HandleWebMessageJsonAsync(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
            root.TryGetProperty("payload", out var payload);

            switch (type)
            {
                case "frontend-ready":
                    _webReady = true;
                    _configStore.Current.SystemAccentHex = Win32Interop.GetWindowsAccentColorHex();
                    _configStore.Current.HasAppleMusicToken = _appleApi.HasUserToken;
                    _configStore.Current.AppleStorefront = _appleApi.Storefront;
                    PushConfigToFrontend();
                    PushCacheStatsToFrontend();
                    PostToAllFrontends("auto-calibration", _autoCalibrator.LastStatus);
                    PostToAllFrontends("app-meta", new
                    {
                        version = AppLogger.AppVersion,
                        repoUrl = UpdateService.RepoUrl,
                        logsDir = AppLogger.LogsDirectory,
                        changelogMarkdown = AppLogger.ReadEmbeddedBriefChangelog()
                    });
                    PostToAllFrontends("update-state", _updateService.LastResult);
                    PushWindowMetricsToFrontend();
                    var snap = await _smtc.ForceRefreshAsync();
                    PostToAllFrontends("playback", snap);
                    if (_currentLyrics is not null
                        && snap.HasSession
                        && string.Equals(_currentLyrics.SongKey, snap.SongKey, StringComparison.OrdinalIgnoreCase)
                        && (_currentLyrics.Lines.Count > 0 || (_isResolving && string.Equals(_resolvingSongKey, snap.SongKey, StringComparison.OrdinalIgnoreCase))))
                    {
                        PostToFrontend("lyrics", _currentLyrics);
                    }
                    else if (snap.HasSession && !string.IsNullOrWhiteSpace(snap.Title))
                    {
                        TriggerLyricsResolution(snap, forceRefresh: false);
                    }
                    if (_splashFinished)
                    {
                        PostToFrontend("main-window-revealed", new { revealedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                    }
                    break;

                case "lyrics-ready":
                    _lyricsReadyTcs.TrySetResult(true);
                    break;

                case "open-settings":
                    OpenOrFocusSettingsWindow();
                    break;

                case "open-apple-music":
                    Win32Interop.ActivateOrLaunchAppleMusic();
                    break;

                case "media-previous":
                    await _smtc.TrySkipPreviousAsync();
                    break;

                case "media-toggle-play-pause":
                    await _smtc.TryTogglePlayPauseAsync();
                    break;

                case "media-next":
                    await _smtc.TrySkipNextAsync();
                    break;

                case "start-drag":
                    if (!_configStore.Current.ClickThrough)
                    {
                        CancelSlideAnimation();
                        if (_configStore.Current.LayoutMode != "floating")
                        {
                            _configStore.Current.LayoutMode = "floating";
                            _configStore.Save();
                            _tray.SyncState(_configStore.Current);
                            PushConfigToFrontend();
                        }
                        Win32Interop.ReleaseCapture();
                        Win32Interop.SendMessage(Handle, Win32Interop.WM_NCLBUTTONDOWN, new IntPtr(Win32Interop.HTCAPTION), IntPtr.Zero);
                        // Persist updated position immediately when drag finishes
                        SaveFloatingGeometry();
                        if (UpdateScreenSideFromBounds()) PushConfigToFrontend();
                    }
                    break;

                case "start-resize":
                    if (!_configStore.Current.ClickThrough)
                    {
                        string edge = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("edge", out var eEl)
                            ? eEl.GetString() ?? "" : "";
                        string lm = _configStore.Current.LayoutMode;
                        int ht = lm switch
                        {
                            "dock-left" => edge == "e" ? Win32Interop.HTRIGHT : 0,
                            "dock-right" => edge == "w" ? Win32Interop.HTLEFT : 0,
                            _ => edge switch
                            {
                                "n" => Win32Interop.HTTOP,
                                "s" => Win32Interop.HTBOTTOM,
                                "w" => Win32Interop.HTLEFT,
                                "e" => Win32Interop.HTRIGHT,
                                "nw" => Win32Interop.HTTOPLEFT,
                                "ne" => Win32Interop.HTTOPRIGHT,
                                "sw" => Win32Interop.HTBOTTOMLEFT,
                                "se" => Win32Interop.HTBOTTOMRIGHT,
                                _ => 0
                            }
                        };
                        if (ht != 0)
                        {
                            CancelSlideAnimation();
                            Win32Interop.ReleaseCapture();
                            Win32Interop.SendMessage(Handle, Win32Interop.WM_NCLBUTTONDOWN, new IntPtr(ht), IntPtr.Zero);
                            SaveFloatingGeometry();
                            PushConfigToFrontend();
                            PushWindowMetricsToFrontend();
                        }
                    }
                    break;

                case "set-modal-active":
                    if (payload.ValueKind == JsonValueKind.Object
                        && payload.TryGetProperty("active", out var actModal)
                        && actModal.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        _mainWindowModalActive = actModal.GetBoolean();
                        ApplyEffectiveClickThrough();
                    }
                    break;

                case "update-config":
                    ApplyPartialConfig(payload);
                    break;

                case "save-color-slot":
                    if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("hexRgb", out var hx) && hx.GetString() is string hexRgb)
                    {
                        _configStore.Current.SaveCustomColorSlot(hexRgb);
                        _configStore.Save();
                        PushConfigToFrontend();
                    }
                    break;

                case "adjust-offset":
                    if (payload.ValueKind == JsonValueKind.Object)
                    {
                        int delta = payload.TryGetProperty("deltaMs", out var dEl) && dEl.TryGetInt32(out var dv) ? dv : 0;
                        string scope = payload.TryGetProperty("scope", out var sEl) ? sEl.GetString() ?? "song" : "song";
                        bool reset = payload.TryGetProperty("reset", out var rEl) && rEl.ValueKind == JsonValueKind.True;
                        AdjustOffset(delta, scope, reset);
                    }
                    break;

                case "set-song-offset":
                    if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("offsetMs", out var om) && om.TryGetInt32(out var omv))
                    {
                        string sk = _smtc.LastSnapshot.SongKey;
                        if (!string.IsNullOrWhiteSpace(sk))
                        {
                            int clamped = Math.Clamp(omv, -3000, 3000);
                            if (clamped == 0) _configStore.Current.SongOffsetsMs.Remove(sk);
                            else _configStore.Current.SongOffsetsMs[sk] = clamped;
                            _configStore.Save();
                            PushConfigToFrontend();
                        }
                    }
                    break;

                case "toggle-click-through":
                    SetClickThrough(!_configStore.Current.ClickThrough);
                    break;

                case "reset-window-and-text":
                    {
                        var cfg = _configStore.Current;
                        cfg.LayoutMode = "dock-right";
                        cfg.ScreenSide = "right";
                        cfg.DockWidthPercent = 24.0;
                        cfg.FloatingX = 100;
                        cfg.FloatingY = 80;
                        cfg.FloatingWidth = 460;
                        cfg.FloatingHeight = 820;
                        cfg.TextAlign = "auto";
                        cfg.FontSize = 26;
                        _configStore.Save();
                        ApplyLayoutGeometry(animate: true);
                        PushWindowMetricsToFrontend();
                        _tray.SyncState(cfg);
                        PushConfigToFrontend();
                        PostToAllFrontends("toast", new { message = "已重置窗口和文本位置大小" });
                    }
                    break;

                case "refresh-lyrics":
                    if (_smtc.LastSnapshot.HasSession)
                    {
                        _pipeline.ClearManualOverride(_smtc.LastSnapshot.SongKey);
                        _pipeline.InvalidateCache(_smtc.LastSnapshot.SongKey);
                        TriggerLyricsResolution(_smtc.LastSnapshot, forceRefresh: true);
                    }
                    break;

                case "search-lyrics":
                    if (payload.ValueKind == JsonValueKind.Object)
                    {
                        string kw = payload.TryGetProperty("keyword", out var kEl) ? kEl.GetString() ?? "" : "";
                        string ar = payload.TryGetProperty("artist", out var aEl) ? aEl.GetString() ?? "" : "";
                        string reqId = payload.TryGetProperty("requestId", out var rEl) ? rEl.GetString() ?? "" : "";
                        await RunManualSearchAsync(kw, ar, reqId);
                    }
                    break;

                case "apply-candidate":
                    if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("candidate", out var cEl))
                    {
                        var cand = JsonSerializer.Deserialize<LyricSearchCandidate>(cEl.GetRawText(), JsonOpts);
                        bool transOnly = payload.TryGetProperty("translationOnly", out var toEl) && toEl.ValueKind == JsonValueKind.True;
                        if (cand is not null)
                        {
                            var applied = await _pipeline.ApplyManualCandidateAsync(cand, transOnly, _smtc.LastSnapshot, _currentLyrics, CancellationToken.None);
                            if (applied is not null)
                            {
                                applied.RequestId = Interlocked.Increment(ref _trackRequestId);
                                _currentLyrics = applied;
                                PostToFrontend("lyrics", applied);
                                PushCacheStatsToFrontend();
                            }
                        }
                    }
                    break;

                case "get-cache-stats":
                    PushCacheStatsToFrontend();
                    break;

                case "clear-cache":
                    {
                        bool resetTrackRecords = payload.ValueKind == JsonValueKind.Object
                            && payload.TryGetProperty("resetTrackRecords", out var rr)
                            && rr.ValueKind == JsonValueKind.True;
                        _pipeline.ClearAllCaches(resetTrackRecords);
                        PushConfigToFrontend();
                        PushCacheStatsToFrontend();
                        PostToAllFrontends("toast", new { message = "缓存已清除，正在重新获取当前歌词" });
                        if (_smtc.LastSnapshot.HasSession && !string.IsNullOrWhiteSpace(_smtc.LastSnapshot.Title))
                        {
                            TriggerLyricsResolution(_smtc.LastSnapshot, forceRefresh: true);
                        }
                    }
                    break;

                case "reset-all-settings":
                    {
                        string sysAccent = Win32Interop.GetWindowsAccentColorHex();
                        _configStore.ResetToDefaults(_appleApi.HasUserToken, sysAccent, _appleApi.Storefront);
                        AutoStartHelper.SetEnabled(false);
                        Win32Interop.SetHighRefreshPowerPolicy(_configStore.Current.FrameRateMode == 120);
                        ApplyLayoutGeometry(animate: true);
                        ApplyWindowModes();
                        _tray.SyncState(_configStore.Current);
                        PushConfigToFrontend();
                        PushCacheStatsToFrontend();
                        PostToAllFrontends("toast", new { message = "已备份旧配置并恢复全部默认设置（含延迟学习记录）" });
                    }
                    break;

                case "export-config":
                    BeginInvoke(HandleExportConfig);
                    break;

                case "import-config":
                    BeginInvoke(HandleImportConfig);
                    break;

                case "open-apple-login":
                    OpenOrFocusAppleLoginWindow();
                    break;

                case "verify-apple-token":
                    {
                        var (valid, sf, msg) = await _appleApi.VerifyTokenAndDetectStorefrontAsync(CancellationToken.None);
                        _configStore.Current.HasAppleMusicToken = _appleApi.HasUserToken;
                        _configStore.Current.AppleStorefront = !string.IsNullOrWhiteSpace(sf) ? sf : _appleApi.Storefront;
                        PushConfigToFrontend();
                        PostToAllFrontends("toast", new { message = msg });
                    }
                    break;

                case "set-apple-token":
                    if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("token", out var tokEl))
                    {
                        string? tok = tokEl.GetString();
                        _appleApi.SetMediaUserToken(tok);
                        var (valid, sf, msg) = await _appleApi.VerifyTokenAndDetectStorefrontAsync(CancellationToken.None);
                        _configStore.Current.HasAppleMusicToken = _appleApi.HasUserToken;
                        _configStore.Current.AppleStorefront = !string.IsNullOrWhiteSpace(sf) ? sf : _appleApi.Storefront;
                        PushConfigToFrontend();
                        PostToAllFrontends("toast", new
                        {
                            message = _appleApi.HasUserToken
                                ? (valid ? $"Apple Music 凭证已保存并验证通过（{msg}）" : $"凭证已保存（{msg}）")
                                : "已清除 Apple Music 凭证"
                        });
                        if (_appleApi.HasUserToken && _smtc.LastSnapshot.HasSession)
                        {
                            _pipeline.InvalidateCache(_smtc.LastSnapshot.SongKey);
                            TriggerLyricsResolution(_smtc.LastSnapshot, forceRefresh: true);
                        }
                    }
                    break;

                case "clear-apple-token":
                    {
                        _appleApi.ClearMediaUserToken();
                        _configStore.Current.HasAppleMusicToken = false;
                        _configStore.Current.AppleStorefront = string.Empty;
                        _configStore.Save(createRollingBackup: false);
                        PushConfigToFrontend();

                        // Sign out and close any open login window first, then wipe WebView2AppleAuth
                        if (_appleLoginWindow is not null && !_appleLoginWindow.IsDisposed)
                        {
                            await _appleLoginWindow.SignOutAndCloseAsync();
                        }
                        await AppleMusicLoginForm.ClearStoredAuthSessionAsync();

                        PostToAllFrontends("toast", new { message = "已退出 Apple Music 登录并清除内置账号会话" });
                    }
                    break;

                case "run-auto-calibration":
                    if (_smtc.LastSnapshot.HasSession && _currentLyrics is { Lines.Count: >= 4 })
                    {
                        _autoCalibrator.StartForTrack(
                            _smtc.LastSnapshot.SongKey,
                            _currentLyrics,
                            manualTrigger: true,
                            existingManualSongOffsetMs: 0,
                            config: _configStore.Current);
                    }
                    else
                    {
                        PostToAllFrontends("toast", new { message = "请先播放带歌词的歌曲后再进行本地自动校准" });
                    }
                    break;

                case "delay-feedback":
                    if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("action", out var actEl) && actEl.GetString() is string act)
                    {
                        string sk = _smtc.LastSnapshot.SongKey;
                        if (string.IsNullOrWhiteSpace(sk))
                        {
                            PostToAllFrontends("toast", new { message = "当前没有正在播放的歌曲" });
                        }
                        else
                        {
                            _autoCalibrator.ApplyUserFeedback(
                                _configStore.Current,
                                sk,
                                _currentLyrics?.PrimarySource,
                                act,
                                out string fbToast);
                            _configStore.Save();
                            PushConfigToFrontend();
                            PostToAllFrontends("toast", new { message = fbToast });
                        }
                    }
                    break;

                case "open-apple-browser":
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "https://music.apple.com/",
                            UseShellExecute = true
                        });
                    }
                    catch { }
                    break;

                case "open-external-url":
                    if (payload.ValueKind == JsonValueKind.Object
                        && payload.TryGetProperty("url", out var urlEl)
                        && urlEl.GetString() is string rawUrl
                        && (rawUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                            || rawUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                            || rawUrl.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = rawUrl,
                                UseShellExecute = true
                            });
                        }
                        catch { }
                    }
                    break;

                case "check-updates":
                    _ = Task.Run(async () =>
                    {
                        var res = await _updateService.CheckForUpdatesAsync(silent: false, CancellationToken.None);
                        if (res.Status == "up-to-date")
                            PostToAllFrontends("toast", new { message = res.Message });
                    });
                    break;

                case "install-update":
                    _ = Task.Run(async () =>
                    {
                        bool launched = await _updateService.DownloadAndInstallAsync(CancellationToken.None);
                        if (launched && !IsDisposed && !_cleanedUp)
                        {
                            try { BeginInvoke(ExitApplication); } catch { }
                        }
                    });
                    break;

                case "open-logs-folder":
                    {
                        string? fileName = payload.ValueKind == JsonValueKind.Object
                            && payload.TryGetProperty("fileName", out var fnEl)
                            ? fnEl.GetString()
                            : null;
                        AppLogger.OpenLogsFolderAndSelect(fileName);
                    }
                    break;

                case "open-detailed-changelog":
                    {
                        var openedPath = AppLogger.OpenDetailedChangelogTxt();
                        if (string.IsNullOrWhiteSpace(openedPath))
                        {
                            PostToAllFrontends("toast", new { message = "打开详细更新内容文档失败" });
                        }
                    }
                    break;

                case "dismiss-crash-report":
                    AppLogger.ClearPendingCrashReport();
                    PostToAllFrontends("pending-crash-report", null);
                    break;

                case "report-frontend-crash":
                    if (payload.ValueKind == JsonValueKind.Object)
                    {
                        string src = payload.TryGetProperty("source", out var sEl) ? sEl.GetString() ?? "Frontend" : "Frontend";
                        string msg = payload.TryGetProperty("message", out var mEl) ? mEl.GetString() ?? "" : "";
                        string stateSummary = $"Layout={_configStore.Current.LayoutMode}, Backdrop={_configStore.Current.BackdropStyle}, Anim={_configStore.Current.AnimationMode}, FPS={_configStore.Current.FrameRateMode}, Song={_smtc.LastSnapshot.SongKey}";
                        var report = AppLogger.LogCrash(src, msg, markPendingNotice: false, runtimeStateSummary: stateSummary);
                        if (report is not null)
                        {
                            PostToAllFrontends("crash-report-saved", report);
                        }
                    }
                    break;

                case "log-error":
                    if (payload.ValueKind == JsonValueKind.Object)
                    {
                        string msg = payload.TryGetProperty("message", out var mEl) ? mEl.GetString() ?? "" : "";
                        var report = AppLogger.LogCrash("Frontend", msg, markPendingNotice: false);
                        if (report is not null)
                        {
                            PostToAllFrontends("crash-report-saved", report);
                        }
                    }
                    break;

                case "close-app":
                    ExitApplication();
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"OnWebMessageReceived error: {ex.Message}");
        }
    }

    private async Task RunManualSearchAsync(string keyword, string artist, string requestId)
    {
        try
        {
            _searchCts?.Cancel();
            _searchCts?.Dispose();
            _searchCts = new CancellationTokenSource();
            var ct = _searchCts.Token;

            var cands = await _pipeline.ManualSearchAsync(keyword, artist, _smtc.LastSnapshot.DurationMs, ct);
            if (!ct.IsCancellationRequested)
            {
                PostToFrontend("search-results", new { requestId, candidates = cands });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLogger.Log($"ManualSearch error: {ex.Message}");
            PostToFrontend("search-results", new { requestId, candidates = Array.Empty<LyricSearchCandidate>() });
        }
    }

    private void HandleExportConfig()
    {
        try
        {
            using var dlg = new SaveFileDialog
            {
                Title = "导出桌面歌词配置备份",
                Filter = "JSON 配置文件 (*.json)|*.json",
                FileName = $"AppleMusicLyrics-config-{DateTime.Now:yyyyMMdd}.json"
            };
            if (dlg.ShowDialog(_settingsWindow is { IsDisposed: false } ? _settingsWindow : this) == DialogResult.OK)
            {
                bool ok = _configStore.ExportToFile(dlg.FileName);
                PostToAllFrontends("toast", new { message = ok ? "配置已成功导出" : "导出配置失败" });
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Export dialog error: {ex.Message}");
        }
    }

    private void HandleImportConfig()
    {
        try
        {
            using var dlg = new OpenFileDialog
            {
                Title = "导入桌面歌词配置备份",
                Filter = "JSON 配置文件 (*.json)|*.json"
            };
            if (dlg.ShowDialog(_settingsWindow is { IsDisposed: false } ? _settingsWindow : this) == DialogResult.OK)
            {
                string sysAccent = Win32Interop.GetWindowsAccentColorHex();
                bool ok = _configStore.ImportFromFile(dlg.FileName, _appleApi.HasUserToken, sysAccent);
                if (ok)
                {
                    AutoStartHelper.SetEnabled(_configStore.Current.AutoStart);
                    Win32Interop.SetHighRefreshPowerPolicy(_configStore.Current.FrameRateMode == 120);
                    ApplyLayoutGeometry(animate: true);
                    ApplyWindowModes();
                    _tray.SyncState(_configStore.Current);
                    PushConfigToFrontend();
                    PushCacheStatsToFrontend();
                    PostToAllFrontends("toast", new { message = "配置已导入并立即生效" });
                }
                else
                {
                    PostToAllFrontends("toast", new { message = "配置文件格式无效，导入失败" });
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"Import dialog error: {ex.Message}");
        }
    }

    private void OnTrackOffsetAutoCalibrated(string songKey, int offsetMs, double confidence)
    {
        if (IsDisposed || _cleanedUp) return;
        BeginInvoke(() =>
        {
            if (IsDisposed || _cleanedUp) return;
            if (!string.Equals(_smtc.LastSnapshot.SongKey, songKey, StringComparison.OrdinalIgnoreCase))
                return;

            var cfg = _configStore.Current;
            if (offsetMs == 0) cfg.SongOffsetsMs.Remove(songKey);
            else cfg.SongOffsetsMs[songKey] = Math.Clamp(offsetMs, -3000, 3000);
            _configStore.Save();
            PushConfigToFrontend();
            if (offsetMs != 0)
            {
                string sign = offsetMs > 0 ? $"+{offsetMs}" : $"{offsetMs}";
                PostToAllFrontends("toast", new { message = $"本地自动校准完成：当前单曲已微调 {sign}ms" });
            }
        });
    }

    private void PushCacheStatsToFrontend()
    {
        PostToAllFrontends("cache-stats", new
        {
            cacheBytes = _pipeline.GetTotalCacheBytes(),
            backupCount = _configStore.GetBackupCount()
        });
    }

    private void ApplyPartialConfig(JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object) return;
        var cfg = _configStore.Current;
        bool isPreview = patch.TryGetProperty("__preview", out var pv) && pv.ValueKind == JsonValueKind.True;
        bool layoutModeChanged = false;
        bool layoutChanged = false;
        bool backdropChanged = false;
        bool backdropModeBoundary = false;
        bool topMostChanged = false;
        bool clickThroughChanged = false;
        bool defaultSourceChanged = false;
        bool customSourcesChanged = false;
        bool frameRateChanged = false;

        var metrics = Win32Interop.GetMonitorDockMetrics(Handle, cfg.MonitorDeviceName);
        int maxW50 = Math.Max(260, (int)Math.Floor(metrics.RcMonitor.Width * 0.50));
        int maxH = Math.Max(240, metrics.RcMonitor.Height);

        if (patch.TryGetProperty("layoutMode", out var lm) && lm.GetString() is string lms)
        {
            if (cfg.LayoutMode != lms) { cfg.LayoutMode = lms; layoutChanged = true; layoutModeChanged = true; }
        }
        if (patch.TryGetProperty("dockWidthPercent", out var dwp) && dwp.TryGetDouble(out var dwv))
        {
            cfg.DockWidthPercent = Math.Clamp(dwv, 18.0, 50.0);
            if (cfg.LayoutMode != "floating") layoutChanged = true;
        }
        if (patch.TryGetProperty("floatingWidth", out var fw) && fw.TryGetInt32(out var fwv))
        {
            cfg.FloatingWidth = Math.Clamp(fwv, 260, maxW50);
            if (cfg.LayoutMode == "floating") layoutChanged = true;
        }
        if (patch.TryGetProperty("floatingHeight", out var fh) && fh.TryGetInt32(out var fhv))
        {
            cfg.FloatingHeight = Math.Clamp(fhv, 240, maxH);
            if (cfg.LayoutMode == "floating") layoutChanged = true;
        }
        if (patch.TryGetProperty("alwaysOnTop", out var aot) && aot.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            cfg.AlwaysOnTop = aot.GetBoolean(); topMostChanged = true;
        }
        if (patch.TryGetProperty("clickThrough", out var ct) && ct.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            cfg.ClickThrough = ct.GetBoolean(); clickThroughChanged = true;
        }
        if (patch.TryGetProperty("autoStart", out var aus) && aus.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            cfg.AutoStart = aus.GetBoolean();
            AutoStartHelper.SetEnabled(cfg.AutoStart);
        }
        if (patch.TryGetProperty("backdropStyle", out var bs) && bs.GetString() is string bss)
        {
            if (cfg.BackdropStyle != bss) backdropModeBoundary = true;
            cfg.BackdropStyle = bss;
            backdropChanged = true;
        }
        if (patch.TryGetProperty("useSystemAccent", out var usa) && usa.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            cfg.UseSystemAccent = usa.GetBoolean();
            cfg.SystemAccentHex = Win32Interop.GetWindowsAccentColorHex();
            backdropChanged = true;
        }
        if (patch.TryGetProperty("activeArgb", out var argb) && argb.GetString() is string argbs)
        {
            cfg.SetActiveArgb(argbs);
            backdropChanged = true;
        }
        if (patch.TryGetProperty("normalColor", out var nc) && nc.GetString() is string ncs) { cfg.NormalColor = ncs; backdropChanged = true; }
        if (patch.TryGetProperty("clearColor", out var cc) && cc.GetString() is string ccs) { cfg.ClearColor = ccs; backdropChanged = true; }
        if (patch.TryGetProperty("opaqueColor", out var oc) && oc.GetString() is string ocs) { cfg.OpaqueColor = ocs; backdropChanged = true; }
        if (patch.TryGetProperty("blurColor", out var bc) && bc.GetString() is string bcs) { cfg.BlurColor = bcs; backdropChanged = true; }
        if (patch.TryGetProperty("acrylicColor", out var ac) && ac.GetString() is string acs) { cfg.AcrylicColor = acs; backdropChanged = true; }
        if (patch.TryGetProperty("blurStrength", out var bsEl) && bsEl.TryGetDouble(out var bsv))
        {
            int clampedStrength = Math.Clamp((int)Math.Round(bsv), 0, 100);
            if (cfg.BlurStrength != clampedStrength)
            {
                if ((cfg.BlurStrength == 0) != (clampedStrength == 0))
                    backdropModeBoundary = true;
                cfg.BlurStrength = clampedStrength;
                if (cfg.BackdropStyle == "blur") backdropChanged = true;
            }
        }

        cfg.CornerRadius = 0;
        if (patch.TryGetProperty("animationMode", out var am) && am.GetString() is string ams && (ams == "fluid" || ams == "smooth"))
            cfg.AnimationMode = ams;
        if (patch.TryGetProperty("frameRateMode", out var frm) && frm.TryGetInt32(out var frmv) && (frmv == 60 || frmv == 120))
        {
            if (cfg.FrameRateMode != frmv) frameRateChanged = true;
            cfg.FrameRateMode = frmv;
        }
        if (patch.TryGetProperty("autoCheckUpdates", out var acu) && acu.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.AutoCheckUpdates = acu.GetBoolean();
        if (patch.TryGetProperty("customLyricsSources", out var clsEl) && clsEl.ValueKind == JsonValueKind.Array)
        {
            try
            {
                var incoming = JsonSerializer.Deserialize<List<CustomLyricsSourceConfig>>(clsEl.GetRawText(), JsonOpts) ?? new();
                var sanitized = new List<CustomLyricsSourceConfig>();
                int idx = 1;
                foreach (var src in incoming)
                {
                    if (src is null) continue;
                    string url = (src.UrlTemplate ?? string.Empty).Trim();
                    string name = (src.Name ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)) continue;
                    if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        && !url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;

                    string id = (src.Id ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(id) || !id.StartsWith("custom-", StringComparison.OrdinalIgnoreCase))
                        id = $"custom-{Guid.NewGuid():N}"[..15];

                    string fmt = (src.Format ?? "auto").Trim().ToLowerInvariant();
                    if (fmt is not ("auto" or "ttml" or "lrc" or "json")) fmt = "auto";

                    var cleanHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (src.Headers is not null)
                    {
                        foreach (var kv in src.Headers)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value is not null)
                                cleanHeaders[kv.Key.Trim()] = kv.Value.Trim();
                        }
                    }

                    sanitized.Add(new CustomLyricsSourceConfig
                    {
                        Id = id,
                        Name = name,
                        UrlTemplate = url,
                        Format = fmt,
                        JsonLyricPath = (src.JsonLyricPath ?? string.Empty).Trim(),
                        JsonTranslationPath = (src.JsonTranslationPath ?? string.Empty).Trim(),
                        JsonRomajiPath = (src.JsonRomajiPath ?? string.Empty).Trim(),
                        Headers = cleanHeaders,
                        Enabled = src.Enabled,
                        Priority = idx++
                    });
                }
                cfg.CustomLyricsSources = sanitized;
                customSourcesChanged = true;

                // Fall back to default AMLL if active default source was a removed/disabled custom source
                if (cfg.DefaultLyricsSource.StartsWith("custom-", StringComparison.OrdinalIgnoreCase)
                    && !cfg.CustomLyricsSources.Any(s => s.Enabled && string.Equals(s.Id, cfg.DefaultLyricsSource, StringComparison.OrdinalIgnoreCase)))
                {
                    cfg.DefaultLyricsSource = "amll-db";
                    defaultSourceChanged = true;
                }
            }
            catch { }
        }
        if (patch.TryGetProperty("defaultLyricsSource", out var dls) && dls.GetString() is string dlss)
        {
            bool isBuiltin = dlss is ("amll-db" or "apple-api" or "netease" or "qq" or "lrclib");
            bool isEnabledCustom = cfg.CustomLyricsSources.Any(s => s.Enabled && string.Equals(s.Id, dlss, StringComparison.OrdinalIgnoreCase));
            if ((isBuiltin || isEnabledCustom) && !string.Equals(cfg.DefaultLyricsSource, dlss, StringComparison.OrdinalIgnoreCase))
            {
                cfg.DefaultLyricsSource = dlss;
                defaultSourceChanged = true;
            }
        }
        if (patch.TryGetProperty("textShadowIntensity", out var tsi) && tsi.TryGetDouble(out var tsiv))
            cfg.TextShadowIntensity = Math.Clamp(tsiv, 0.0, 1.5);
        if (patch.TryGetProperty("fontSize", out var fs) && fs.TryGetInt32(out var fsv))
            cfg.FontSize = Math.Clamp(fsv, 16, 42);
        if (patch.TryGetProperty("enableBlurDepth", out var ebd) && ebd.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.EnableBlurDepth = ebd.GetBoolean();
        if (patch.TryGetProperty("enableSpring", out var esp) && esp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.EnableSpring = esp.GetBoolean();
        if (patch.TryGetProperty("enableScale", out var esc) && esc.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.EnableScale = esc.GetBoolean();
        if (patch.TryGetProperty("globalOffsetMs", out var go) && go.TryGetInt32(out var gov))
            cfg.GlobalOffsetMs = Math.Clamp(gov, -3000, 3000);
        if (patch.TryGetProperty("textAlign", out var ta) && ta.GetString() is string tas
            && tas is ("auto" or "mirror" or "left" or "center" or "right"))
            cfg.TextAlign = tas;
        if (patch.TryGetProperty("showRomaji", out var sr) && sr.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.ShowRomaji = sr.GetBoolean();
        if (patch.TryGetProperty("showTranslation", out var st) && st.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.ShowTranslation = st.GetBoolean();
        if (patch.TryGetProperty("autoRomajiFallback", out var arf) && arf.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.AutoRomajiFallback = arf.GetBoolean();
        if (patch.TryGetProperty("enableOnlineComplement", out var eoc) && eoc.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.EnableOnlineComplement = eoc.GetBoolean();
        if (patch.TryGetProperty("autoCalibrateLatency", out var acl) && acl.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            cfg.AutoCalibrateLatency = acl.GetBoolean();
            if (!cfg.AutoCalibrateLatency) _autoCalibrator.StopSession();
        }

        // P0 #2: Decouple live slider preview from disk I/O + rolling backups
        if (isPreview)
        {
            _configSaveDebounce.Stop();
            _configSaveDebounce.Start();
        }
        else
        {
            _configSaveDebounce.Stop();
            _configStore.Save();
        }

        if (layoutChanged)
        {
            ApplyLayoutGeometry(animate: layoutModeChanged && !isPreview);
            PushWindowMetricsToFrontend();
        }
        if (backdropChanged)
        {
            if (_compositionBackdrop is { IsActive: true })
                ApplyBackdropAndCornersImmediate(forceReapply: false);
            else if (backdropModeBoundary || !isPreview)
                ApplyBackdropAndCornersImmediate(forceReapply: backdropModeBoundary);
            else
                ScheduleThrottledBackdropApply();
        }
        if (topMostChanged) SyncTopMostAndChildZOrder();
        if (clickThroughChanged) ApplyEffectiveClickThrough();
        if (frameRateChanged) Win32Interop.SetHighRefreshPowerPolicy(cfg.FrameRateMode == 120);

        if (!isPreview) _tray.SyncState(cfg);
        PushConfigToFrontend();

        if ((defaultSourceChanged || customSourcesChanged) && !isPreview && _smtc.LastSnapshot.HasSession && !string.IsNullOrWhiteSpace(_smtc.LastSnapshot.Title))
        {
            if (defaultSourceChanged)
                _pipeline.ClearManualOverride(_smtc.LastSnapshot.SongKey);
            _pipeline.InvalidateCache(_smtc.LastSnapshot.SongKey);
            TriggerLyricsResolution(_smtc.LastSnapshot, forceRefresh: true);
        }
    }

    private void AdjustOffset(int deltaMs, string scope, bool reset)
    {
        var cfg = _configStore.Current;
        string songKey = _smtc.LastSnapshot.SongKey;

        if (scope == "global")
        {
            cfg.GlobalOffsetMs = reset ? 0 : Math.Clamp(cfg.GlobalOffsetMs + deltaMs, -3000, 3000);
        }
        else if (!string.IsNullOrWhiteSpace(songKey))
        {
            int cur = cfg.SongOffsetsMs.TryGetValue(songKey, out var v) ? v : 0;
            int next = reset ? 0 : Math.Clamp(cur + deltaMs, -3000, 3000);
            if (next == 0) cfg.SongOffsetsMs.Remove(songKey);
            else cfg.SongOffsetsMs[songKey] = next;
        }

        _configStore.Save();
        PushConfigToFrontend();
    }

    private void PushConfigToFrontend()
    {
        _configStore.Current.HasAppleMusicToken = _appleApi.HasUserToken;
        _configStore.Current.AppleStorefront = _appleApi.Storefront;
        PostToAllFrontends("config", _configStore.Current);
    }

    // ==================== SMTC & LYRICS PIPELINE ====================

    private void OnSmtcSnapshotUpdated(PlaybackSnapshot snapshot)
    {
        if (!snapshot.HasSession)
        {
            Interlocked.Increment(ref _trackRequestId);
            try { _lyricsCts?.Cancel(); } catch { }
            _isResolving = false;
            _resolvingSongKey = string.Empty;
            _autoCalibrator.StopSession();
            _currentLyrics = null;
            PostToFrontend("lyrics", null);
            PostToAllFrontends("playback", snapshot);
            return;
        }

        int songOff = !string.IsNullOrWhiteSpace(snapshot.SongKey)
            && _configStore.Current.SongOffsetsMs.TryGetValue(snapshot.SongKey, out var v) ? v : 0;
        _autoCalibrator.UpdatePlaybackState(snapshot, _configStore.Current.GlobalOffsetMs, songOff);
        PostToAllFrontends("playback", snapshot);

        // Self-heal: if snapshot carries a valid track that still has no matching lyrics & isn't resolving,
        // automatically trigger lyrics resolution without requiring the user to press Refresh.
        if (!string.IsNullOrWhiteSpace(snapshot.Title)
            && !string.IsNullOrWhiteSpace(snapshot.SongKey)
            && (_currentLyrics is null
                || !string.Equals(_currentLyrics.SongKey, snapshot.SongKey, StringComparison.OrdinalIgnoreCase))
            && (!_isResolving || !string.Equals(_resolvingSongKey, snapshot.SongKey, StringComparison.OrdinalIgnoreCase)))
        {
            TriggerLyricsResolution(snapshot, forceRefresh: false);
        }
    }

    private void OnSmtcTrackChanged(PlaybackSnapshot snapshot)
    {
        long reqId = Interlocked.Increment(ref _trackRequestId);
        try { _lyricsCts?.Cancel(); } catch { }
        try { _searchCts?.Cancel(); } catch { }
        _autoCalibrator.StopSession();
        int songOff = !string.IsNullOrWhiteSpace(snapshot.SongKey)
            && _configStore.Current.SongOffsetsMs.TryGetValue(snapshot.SongKey, out var v) ? v : 0;
        _autoCalibrator.UpdatePlaybackState(snapshot, _configStore.Current.GlobalOffsetMs, songOff);

        // v1.6.1 (Fix #10): Immediately clear previous track lyrics on frame 0 with monotonic RequestId
        _currentLyrics = new LyricDocumentDto
        {
            RequestId = reqId,
            SongKey = snapshot.SongKey,
            PrimarySource = "none",
            IsFinal = false,
            StatusMessage = "正在并发检索歌词与译文…"
        };
        PostToAllFrontends("playback", snapshot);
        PostToFrontend("lyrics", _currentLyrics);
        TriggerLyricsResolution(snapshot, forceRefresh: false, explicitReqId: reqId);
    }

    private void OnAppleCacheFileChanged()
    {
        var snap = _smtc.LastSnapshot;
        if (!snap.HasSession || string.IsNullOrWhiteSpace(snap.Title)) return;
        long snapshotReqId = Volatile.Read(ref _trackRequestId);

        _ = Task.Run(async () =>
        {
            try
            {
                var upgraded = await _pipeline.TrySilentCacheUpgradeAsync(snap, _currentLyrics, CancellationToken.None);
                if (upgraded is not null
                    && snapshotReqId == Volatile.Read(ref _trackRequestId)
                    && string.Equals(upgraded.SongKey, _smtc.LastSnapshot.SongKey, StringComparison.OrdinalIgnoreCase))
                {
                    upgraded.RequestId = snapshotReqId;
                    _currentLyrics = upgraded;
                    PostToFrontend("lyrics", upgraded);
                    PushCacheStatsToFrontend();
                }
            }
            catch { }
        });
    }

    private void TriggerLyricsResolution(PlaybackSnapshot snapshot, bool forceRefresh, long? explicitReqId = null)
    {
        if (!forceRefresh
            && explicitReqId is null
            && _isResolving
            && !string.IsNullOrWhiteSpace(snapshot.SongKey)
            && string.Equals(_resolvingSongKey, snapshot.SongKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        long reqId = explicitReqId ?? Interlocked.Increment(ref _trackRequestId);
        _resolvingSongKey = snapshot.SongKey;
        _isResolving = true;
        try { _lyricsCts?.Cancel(); } catch { }
        var localCts = new CancellationTokenSource();
        _lyricsCts = localCts;
        var ct = localCts.Token;

        bool IsStillCurrentRequest()
            => !ct.IsCancellationRequested
               && reqId == Volatile.Read(ref _trackRequestId)
               && (!_smtc.LastSnapshot.HasSession
                   || string.Equals(_smtc.LastSnapshot.SongKey, snapshot.SongKey, StringComparison.OrdinalIgnoreCase));

        _ = Task.Run(async () =>
        {
            try
            {
                var doc = await _pipeline.ResolveLyricsAsync(
                    snapshot,
                    forceRefresh,
                    progressive =>
                    {
                        if (IsStillCurrentRequest()
                            && string.Equals(progressive.SongKey, snapshot.SongKey, StringComparison.OrdinalIgnoreCase))
                        {
                            progressive.RequestId = reqId;
                            _currentLyrics = progressive;
                            PostToFrontend("lyrics", progressive);
                        }
                    },
                    ct
                );

                if (!IsStillCurrentRequest()
                    || !string.Equals(doc.SongKey, snapshot.SongKey, StringComparison.OrdinalIgnoreCase))
                    return;

                doc.RequestId = reqId;
                _currentLyrics = doc;
                PostToFrontend("lyrics", doc);
                PushCacheStatsToFrontend();

                // Trigger lightweight local WASAPI vocal-envelope auto-calibration for this track
                if (_configStore.Current.AutoCalibrateLatency && doc.Lines.Count >= 4)
                {
                    int existingSongOff = _configStore.Current.SongOffsetsMs.TryGetValue(snapshot.SongKey, out var ev) ? ev : 0;
                    _autoCalibrator.StartForTrack(
                        snapshot.SongKey,
                        doc,
                        manualTrigger: false,
                        existingManualSongOffsetMs: existingSongOff,
                        config: _configStore.Current);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                AppLogger.Log($"TriggerLyricsResolution error: {ex.Message}");
            }
            finally
            {
                if (ReferenceEquals(_lyricsCts, localCts))
                {
                    _isResolving = false;
                }
            }
        }, ct);
    }

    // ==================== LAYOUT, TASKBAR AUTO-HIDE, WIDTH CLAMP & Z-ORDER ====================

    private void OnTaskbarWatchTick(object? sender, EventArgs e)
    {
        if (IsDisposed || _cleanedUp || !IsHandleCreated || _applyingLayout || _slideTimer.Enabled) return;
        try
        {
            var cfg = _configStore.Current;
            var current = Win32Interop.GetMonitorDockMetrics(Handle, cfg.MonitorDeviceName);
            bool changed = current.IsTaskbarAutoHide != _lastMonitorMetrics.IsTaskbarAutoHide
                || current.RcMonitor != _lastMonitorMetrics.RcMonitor
                || current.RcWork != _lastMonitorMetrics.RcWork
                || current.EffectiveDockRect != _lastMonitorMetrics.EffectiveDockRect;
            if (changed)
            {
                _lastMonitorMetrics = current;
                if (cfg.LayoutMode != "floating")
                {
                    ApplyLayoutGeometry(animate: false);
                }
                PushWindowMetricsToFrontend();
            }
        }
        catch { }
    }

    private void PushWindowMetricsToFrontend()
    {
        if (IsDisposed || _cleanedUp || !IsHandleCreated) return;
        try
        {
            var m = Win32Interop.GetMonitorDockMetrics(Handle, _configStore.Current.MonitorDeviceName);
            int monW = Math.Max(520, m.RcMonitor.Width);
            int monH = Math.Max(400, m.RcMonitor.Height);
            int maxW = Math.Max(260, (int)Math.Floor(monW * 0.50));
            PostToAllFrontends("window-metrics", new
            {
                monitorWidthPx = monW,
                monitorHeightPx = monH,
                maxWidthPx = maxW,
                maxHeightPx = monH,
                currentWidthPx = Width,
                currentHeightPx = Height,
                isTaskbarAutoHide = m.IsTaskbarAutoHide
            });
        }
        catch { }
    }

    private void ApplyLayoutGeometry(bool animate = false, bool keepOffScreen = false)
    {
        CancelSlideAnimation();
        var cfg = _configStore.Current;
        var metrics = Win32Interop.GetMonitorDockMetrics(IsHandleCreated ? Handle : IntPtr.Zero, cfg.MonitorDeviceName);
        _lastMonitorMetrics = metrics;

        var mon = metrics.RcMonitor;
        var dock = metrics.EffectiveDockRect;
        int maxW50 = Math.Max(260, (int)Math.Floor(mon.Width * 0.50));

        Rectangle target;
        string targetSide;

        if (cfg.LayoutMode == "dock-left" || cfg.LayoutMode == "dock-right")
        {
            double ratio = Math.Clamp(cfg.DockWidthPercent, 18.0, 50.0) / 100.0;
            int minW = Math.Max(260, (int)Math.Round(mon.Width * 0.18));
            int width = Math.Clamp((int)Math.Round(mon.Width * ratio), Math.Min(minW, maxW50), maxW50);
            int height = Math.Max(240, dock.Height);
            int x = cfg.LayoutMode == "dock-left" ? dock.Left : dock.Right - width;
            int y = dock.Top;
            target = new Rectangle(x, y, width, height);
            targetSide = cfg.LayoutMode == "dock-left" ? "left" : "right";
        }
        else
        {
            int w = Math.Clamp(cfg.FloatingWidth, 260, maxW50);
            int h = Math.Clamp(cfg.FloatingHeight, 240, Math.Max(240, mon.Height));
            cfg.FloatingWidth = w;
            cfg.FloatingHeight = h;
            int x = Math.Clamp(cfg.FloatingX, mon.Left - w + 80, mon.Right - 80);
            int y = Math.Clamp(cfg.FloatingY, mon.Top, mon.Bottom - 80);
            target = new Rectangle(x, y, w, h);
            int winCenter = x + w / 2;
            int monCenter = mon.Left + mon.Width / 2;
            targetSide = winCenter >= monCenter ? "right" : "left";
        }

        if (keepOffScreen)
        {
            _applyingLayout = true;
            try
            {
                if (IsHandleCreated)
                    Win32Interop.SetWindowBoundsPhysical(Handle, -32000, -32000, target.Width, target.Height);
                else
                    SetBounds(-32000, -32000, target.Width, target.Height);
                cfg.ScreenSide = targetSide;
            }
            finally
            {
                _applyingLayout = false;
            }
            return;
        }

        bool shouldAnimate = animate
            && Visible
            && IsHandleCreated
            && (Math.Abs(Left - target.X) > 6 || Math.Abs(Top - target.Y) > 6 || Math.Abs(Width - target.Width) > 6);

        if (shouldAnimate)
        {
            _applyingLayout = true;
            _slideStartRect = Bounds;
            _slideTargetRect = target;
            _slideMonCenterX = mon.Left + mon.Width / 2;
            _slideTargetSide = targetSide;
            _slideMidpointFlipped = cfg.ScreenSide == targetSide;
            _slideWatch.Restart();
            _slideTimer.Start();
            return;
        }

        _applyingLayout = true;
        try
        {
            if (IsHandleCreated)
                Win32Interop.SetWindowBoundsPhysical(Handle, target.X, target.Y, target.Width, target.Height);
            else
                SetBounds(target.X, target.Y, target.Width, target.Height);
            cfg.ScreenSide = targetSide;
        }
        finally
        {
            _applyingLayout = false;
        }
    }

    /// <summary>
    /// Evaluates CSS cubic-bezier(0.16, 1.0, 0.3, 1.0) (Apple / Expo soft landing curve):
    /// swift departure followed by an extended, silky deceleration onto the dock edge.
    /// </summary>
    private static double EvalCubicBezierOutExpo(double x)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        const double x1 = 0.16, y1 = 1.0, x2 = 0.30, y2 = 1.0;

        // Solve Bx(t) = x via binary search (16 iterations -> accuracy < 2e-5)
        double lo = 0.0, hi = 1.0, t = x;
        for (int i = 0; i < 16; i++)
        {
            t = 0.5 * (lo + hi);
            double mt = 1.0 - t;
            double bx = 3.0 * mt * mt * t * x1 + 3.0 * mt * t * t * x2 + t * t * t;
            if (bx < x) lo = t;
            else hi = t;
        }
        double inv = 1.0 - t;
        return 3.0 * inv * inv * t * y1 + 3.0 * inv * t * t * y2 + t * t * t;
    }

    private void OnSlideAnimationTick(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated || _cleanedUp)
        {
            CancelSlideAnimation();
            return;
        }

        try
        {
            double rawT = Math.Clamp(_slideWatch.Elapsed.TotalMilliseconds / SlideDurationMs, 0.0, 1.0);
            double ease = EvalCubicBezierOutExpo(rawT);

            int curX = (int)Math.Round(_slideStartRect.X + (_slideTargetRect.X - _slideStartRect.X) * ease);
            int curY = (int)Math.Round(_slideStartRect.Y + (_slideTargetRect.Y - _slideStartRect.Y) * ease);
            int curW = (int)Math.Round(_slideStartRect.Width + (_slideTargetRect.Width - _slideStartRect.Width) * ease);
            int curH = (int)Math.Round(_slideStartRect.Height + (_slideTargetRect.Height - _slideStartRect.Height) * ease);

            bool sameSize = _slideStartRect.Width == _slideTargetRect.Width && _slideStartRect.Height == _slideTargetRect.Height;
            uint flags = Win32Interop.SWP_NOZORDER | Win32Interop.SWP_NOACTIVATE | (sameSize ? Win32Interop.SWP_NOSIZE : 0);
            Win32Interop.SetWindowPos(Handle, IntPtr.Zero, curX, curY, curW, curH, flags);

            if (!_slideMidpointFlipped)
            {
                int curCenterX = curX + curW / 2;
                bool crossedToRight = _slideTargetSide == "right" && curCenterX >= _slideMonCenterX;
                bool crossedToLeft = _slideTargetSide == "left" && curCenterX < _slideMonCenterX;
                if (crossedToRight || crossedToLeft)
                {
                    _slideMidpointFlipped = true;
                    _configStore.Current.ScreenSide = _slideTargetSide;
                    PushConfigToFrontend();
                }
            }

            if (rawT >= 1.0)
            {
                _slideTimer.Stop();
                _slideWatch.Stop();
                Win32Interop.SetWindowPos(
                    Handle,
                    IntPtr.Zero,
                    _slideTargetRect.X,
                    _slideTargetRect.Y,
                    _slideTargetRect.Width,
                    _slideTargetRect.Height,
                    Win32Interop.SWP_NOZORDER | Win32Interop.SWP_NOACTIVATE
                );
                _applyingLayout = false;

                if (_configStore.Current.ScreenSide != _slideTargetSide)
                {
                    _configStore.Current.ScreenSide = _slideTargetSide;
                    PushConfigToFrontend();
                }
            }
        }
        catch
        {
            CancelSlideAnimation();
        }
    }

    private void CancelSlideAnimation()
    {
        if (_slideTimer.Enabled)
        {
            _slideTimer.Stop();
            _slideWatch.Stop();
            _applyingLayout = false;
        }
    }

    private bool UpdateScreenSideFromBounds()
    {
        var cfg = _configStore.Current;
        string nextSide;
        if (cfg.LayoutMode == "dock-left")
        {
            nextSide = "left";
        }
        else if (cfg.LayoutMode == "dock-right")
        {
            nextSide = "right";
        }
        else
        {
            var screen = IsHandleCreated ? Screen.FromHandle(Handle) : (Screen.PrimaryScreen ?? Screen.AllScreens[0]);
            var work = screen.WorkingArea;
            int winCenterX = Left + Width / 2;
            int monCenterX = work.Left + work.Width / 2;
            nextSide = winCenterX >= monCenterX ? "right" : "left";
        }

        if (cfg.ScreenSide != nextSide)
        {
            cfg.ScreenSide = nextSide;
            return true;
        }
        return false;
    }

    private static Screen FindSavedOrPrimaryScreen(string deviceName)
    {
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            var match = Screen.AllScreens.FirstOrDefault(s => s.DeviceName.Equals(deviceName, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match;
        }
        return Screen.PrimaryScreen ?? Screen.AllScreens[0];
    }

    private void ScheduleSaveFloatingGeometry()
    {
        if (!_splashFinished || _applyingLayout || !Visible || _cleanedUp) return;
        var cfg = _configStore.Current;
        if (cfg.LayoutMode == "floating")
        {
            if (UpdateScreenSideFromBounds())
                PushConfigToFrontend();
        }
        else if (IsHandleCreated)
        {
            var m = Win32Interop.GetMonitorDockMetrics(Handle, cfg.MonitorDeviceName);
            if (m.RcMonitor.Width > 0)
            {
                double pct = Math.Clamp(Math.Round(Width * 100.0 / m.RcMonitor.Width, 1), 18.0, 50.0);
                if (Math.Abs(cfg.DockWidthPercent - pct) >= 0.2)
                {
                    cfg.DockWidthPercent = pct;
                    PushConfigToFrontend();
                }
            }
        }
        _saveBoundsDebounce.Stop();
        _saveBoundsDebounce.Start();
    }

    private void SaveFloatingGeometry()
    {
        if (!_splashFinished || _applyingLayout || !IsHandleCreated || IsDisposed || _cleanedUp) return;
        try
        {
            var cfg = _configStore.Current;
            var metrics = Win32Interop.GetMonitorDockMetrics(Handle, null);
            cfg.MonitorDeviceName = metrics.DeviceName;
            cfg.LastDpi = (int)Win32Interop.GetDpiForWindow(Handle);

            int maxW50 = Math.Max(260, (int)Math.Floor(metrics.RcMonitor.Width * 0.50));
            int maxH = Math.Max(240, metrics.RcMonitor.Height);

            if (cfg.LayoutMode == "floating")
            {
                cfg.FloatingX = Left;
                cfg.FloatingY = Top;
                cfg.FloatingWidth = Math.Clamp(Width, 260, maxW50);
                cfg.FloatingHeight = Math.Clamp(Height, 240, maxH);
            }
            else if (metrics.RcMonitor.Width > 0)
            {
                cfg.DockWidthPercent = Math.Clamp(Math.Round(Width * 100.0 / metrics.RcMonitor.Width, 1), 18.0, 50.0);
            }
            _configStore.Save();
        }
        catch { }
    }

    private void ApplyWindowModes()
    {
        if (!IsHandleCreated || IsDisposed) return;
        ApplyBackdropAndCornersImmediate(forceReapply: false);
        SyncTopMostAndChildZOrder();
        ApplyEffectiveClickThrough();
    }

    private void ApplyEffectiveClickThrough()
    {
        if (!IsHandleCreated || IsDisposed || _cleanedUp) return;
        // v1.6 (P0 #3): Temporarily suspend OS click-through while any interactive modal is mounted inside main window
        bool effectiveClickThrough = _configStore.Current.ClickThrough && !_mainWindowModalActive;
        Win32Interop.SetClickThrough(Handle, effectiveClickThrough);
    }

    private void SyncTopMostAndChildZOrder()
    {
        if (!IsHandleCreated || IsDisposed || _cleanedUp) return;
        bool topMost = _configStore.Current.AlwaysOnTop;
        Win32Interop.SetTopMost(Handle, topMost);

        // v1.6 (P0 #7): Auxiliary windows MUST stay strictly above the main lyrics window when TopMost is active
        if (_settingsWindow is { IsDisposed: false })
            _settingsWindow.SyncZOrderAbove(Handle, topMost);
        if (_appleLoginWindow is { IsDisposed: false })
            _appleLoginWindow.SyncZOrderAbove(Handle, topMost);
        if (_crashWindow is { IsDisposed: false, IsHandleCreated: true })
        {
            _crashWindow.TopMost = topMost;
            Win32Interop.EnforceWindowAbove(_crashWindow.Handle, Handle, topMost, activate: false);
        }
    }

    private void ScheduleThrottledBackdropApply()
    {
        if (!IsHandleCreated || IsDisposed || _cleanedUp) return;
        double elapsedMs = (DateTime.UtcNow - _lastDwmApplyUtc).TotalMilliseconds;
        if (elapsedMs >= 100.0)
        {
            _pendingDwmApply = false;
            _dwmThrottleTimer.Stop();
            ApplyBackdropAndCornersImmediate(forceReapply: false);
        }
        else
        {
            _pendingDwmApply = true;
            if (!_dwmThrottleTimer.Enabled)
                _dwmThrottleTimer.Start();
        }
    }

    private void ApplyBackdropAndCorners() => ApplyBackdropAndCornersImmediate(forceReapply: false);

    private void ApplyBackdropAndCornersImmediate(bool forceReapply)
    {
        if (!IsHandleCreated || IsDisposed || _cleanedUp) return;
        _dwmThrottleTimer.Stop();
        _pendingDwmApply = false;
        _lastDwmApplyUtc = DateTime.UtcNow;

        var cfg = _configStore.Current;
        if (_compositionBackdrop is { IsActive: true })
        {
            if (forceReapply)
            {
                Win32Interop.InitializeCompositionHostFrame(Handle);
            }
            _compositionBackdrop.Apply(cfg.BackdropStyle, cfg.BlurStrength);
        }
        else
        {
            Win32Interop.ApplyBackdrop(Handle, cfg.BackdropStyle, cfg.GetEffectiveArgb(), cfg.BlurStrength, forceReapply);
        }
        if (_webView.CoreWebView2 is not null)
        {
            _webView.DefaultBackgroundColor = Color.Transparent;
        }
    }

    private void SetClickThrough(bool enable)
    {
        _configStore.Current.ClickThrough = enable;
        _configStore.Save();
        ApplyEffectiveClickThrough();
        _tray.SyncState(_configStore.Current);
        PushConfigToFrontend();
        if (enable)
        {
            _tray.ShowBalloon("鼠标穿透已锁定", "右键点击系统托盘图标可随时解锁交互");
        }
    }

    // ==================== SYSTEM TRAY (ZERO GLOBAL HOTKEYS) ====================

    private void WireTrayEvents()
    {
        _tray.ToggleClickThroughRequested += () => SetClickThrough(!_configStore.Current.ClickThrough);
        _tray.ToggleTopMostRequested += () =>
        {
            _configStore.Current.AlwaysOnTop = !_configStore.Current.AlwaysOnTop;
            _configStore.Save();
            SyncTopMostAndChildZOrder();
            _tray.SyncState(_configStore.Current);
            PushConfigToFrontend();
        };
        _tray.ToggleVisibilityRequested += () =>
        {
            Visible = !Visible;
            if (Visible)
            {
                ApplyBackdropAndCorners();
                SyncTopMostAndChildZOrder();
            }
        };
        _tray.LayoutModeRequested += mode =>
        {
            _configStore.Current.LayoutMode = mode;
            _configStore.Save();
            ApplyLayoutGeometry(animate: true);
            _tray.SyncState(_configStore.Current);
            PushConfigToFrontend();
        };
        _tray.BackdropStyleRequested += style =>
        {
            _configStore.Current.BackdropStyle = style;
            _configStore.Save();
            ApplyBackdropAndCornersImmediate(forceReapply: true);
            _tray.SyncState(_configStore.Current);
            PushConfigToFrontend();
        };
        _tray.BlurStrengthRequested += strength =>
        {
            _configStore.Current.BlurStrength = Math.Clamp(strength, 0, 100);
            _configStore.Save();
            if (_configStore.Current.BackdropStyle == "blur") ApplyBackdropAndCorners();
            _tray.SyncState(_configStore.Current);
            PushConfigToFrontend();
        };
        _tray.AnimationModeRequested += mode =>
        {
            _configStore.Current.AnimationMode = mode;
            _configStore.Save();
            _tray.SyncState(_configStore.Current);
            PushConfigToFrontend();
        };
        _tray.OpenSettingsRequested += OpenOrFocusSettingsWindow;
        _tray.OpenSearchRequested += () =>
        {
            if (!Visible) Visible = true;
            if (_configStore.Current.ClickThrough) SetClickThrough(false);
            Activate();
            PostToFrontend("open-search", null);
        };
        _tray.ToggleAutoStartRequested += () =>
        {
            _configStore.Current.AutoStart = !_configStore.Current.AutoStart;
            AutoStartHelper.SetEnabled(_configStore.Current.AutoStart);
            _configStore.Save();
            _tray.SyncState(_configStore.Current);
            PushConfigToFrontend();
        };
        _tray.ExitRequested += ExitApplication;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Win32Interop.WM_DWMCOLORIZATIONCOLORCHANGED)
        {
            // Real-time Windows system accent color sync
            string nextAccent = Win32Interop.GetWindowsAccentColorHex();
            if (!string.Equals(_configStore.Current.SystemAccentHex, nextAccent, StringComparison.OrdinalIgnoreCase))
            {
                _configStore.Current.SystemAccentHex = nextAccent;
                if (_configStore.Current.UseSystemAccent)
                    ApplyBackdropAndCorners();
                PushConfigToFrontend();
            }
        }
        else if (m.Msg == Win32Interop.WM_DISPLAYCHANGE || m.Msg == Win32Interop.WM_SETTINGCHANGE || m.Msg == Win32Interop.WM_DPICHANGED)
        {
            BeginInvoke(() =>
            {
                if (_configStore.Current.LayoutMode != "floating")
                    ApplyLayoutGeometry(animate: false);
                PushWindowMetricsToFrontend();
            });
        }
        else if (m.Msg == Win32Interop.WM_GETMINMAXINFO && IsHandleCreated)
        {
            base.WndProc(ref m);
            try
            {
                var metrics = Win32Interop.GetMonitorDockMetrics(Handle, _configStore.Current.MonitorDeviceName);
                int maxW50 = Math.Max(260, (int)Math.Floor(metrics.RcMonitor.Width * 0.50));
                int maxH = Math.Max(240, metrics.RcMonitor.Height);
                var mmi = Marshal.PtrToStructure<Win32Interop.MINMAXINFO>(m.LParam);
                mmi.ptMinTrackSize.X = 260;
                mmi.ptMinTrackSize.Y = 240;
                mmi.ptMaxTrackSize.X = maxW50;
                mmi.ptMaxTrackSize.Y = maxH;
                Marshal.StructureToPtr(mmi, m.LParam, true);
            }
            catch { }
            return;
        }
        else if (m.Msg == Win32Interop.WM_SIZING && IsHandleCreated)
        {
            try
            {
                var cfg = _configStore.Current;
                var metrics = Win32Interop.GetMonitorDockMetrics(Handle, cfg.MonitorDeviceName);
                var mon = metrics.RcMonitor;
                var dock = metrics.EffectiveDockRect;
                int maxW50 = Math.Max(260, (int)Math.Floor(mon.Width * 0.50));
                int minDockW = Math.Min(maxW50, Math.Max(260, (int)Math.Round(mon.Width * 0.18)));
                int edge = m.WParam.ToInt32();
                var rect = Marshal.PtrToStructure<Win32Interop.RECT>(m.LParam);

                if (cfg.LayoutMode == "dock-left")
                {
                    // Anchor strictly to left screen edge and taskbar-adapted height; only right edge resizes width
                    rect.Left = dock.Left;
                    rect.Top = dock.Top;
                    rect.Bottom = dock.Bottom;
                    int w = Math.Clamp(rect.Right - rect.Left, minDockW, maxW50);
                    rect.Right = rect.Left + w;
                }
                else if (cfg.LayoutMode == "dock-right")
                {
                    // Anchor strictly to right screen edge and taskbar-adapted height; only left edge resizes width
                    rect.Right = dock.Right;
                    rect.Top = dock.Top;
                    rect.Bottom = dock.Bottom;
                    int w = Math.Clamp(rect.Right - rect.Left, minDockW, maxW50);
                    rect.Left = rect.Right - w;
                }
                else
                {
                    int w = rect.Right - rect.Left;
                    int h = rect.Bottom - rect.Top;
                    if (w > maxW50)
                    {
                        if (edge is Win32Interop.WMSZ_LEFT or Win32Interop.WMSZ_TOPLEFT or Win32Interop.WMSZ_BOTTOMLEFT)
                            rect.Left = rect.Right - maxW50;
                        else
                            rect.Right = rect.Left + maxW50;
                    }
                    else if (w < 260)
                    {
                        if (edge is Win32Interop.WMSZ_LEFT or Win32Interop.WMSZ_TOPLEFT or Win32Interop.WMSZ_BOTTOMLEFT)
                            rect.Left = rect.Right - 260;
                        else
                            rect.Right = rect.Left + 260;
                    }

                    if (h > mon.Height)
                    {
                        if (edge is Win32Interop.WMSZ_TOP or Win32Interop.WMSZ_TOPLEFT or Win32Interop.WMSZ_TOPRIGHT)
                            rect.Top = rect.Bottom - mon.Height;
                        else
                            rect.Bottom = rect.Top + mon.Height;
                    }
                    else if (h < 240)
                    {
                        if (edge is Win32Interop.WMSZ_TOP or Win32Interop.WMSZ_TOPLEFT or Win32Interop.WMSZ_TOPRIGHT)
                            rect.Top = rect.Bottom - 240;
                        else
                            rect.Bottom = rect.Top + 240;
                    }
                }

                Marshal.StructureToPtr(rect, m.LParam, true);
                m.Result = new IntPtr(1);
                return;
            }
            catch { }
        }
        else if (m.Msg == Win32Interop.WM_NCHITTEST && !_configStore.Current.ClickThrough)
        {
            int x = unchecked((short)(m.LParam.ToInt64() & 0xFFFF));
            int y = unchecked((short)((m.LParam.ToInt64() >> 16) & 0xFFFF));
            var pt = PointToClient(new Point(x, y));
            bool left = pt.X <= ResizeBorderPx;
            bool right = pt.X >= Width - ResizeBorderPx;
            bool top = pt.Y <= ResizeBorderPx;
            bool bottom = pt.Y >= Height - ResizeBorderPx;
            string lm = _configStore.Current.LayoutMode;

            if (lm == "dock-left")
            {
                if (right) { m.Result = new IntPtr(Win32Interop.HTRIGHT); return; }
            }
            else if (lm == "dock-right")
            {
                if (left) { m.Result = new IntPtr(Win32Interop.HTLEFT); return; }
            }
            else
            {
                if (top && left) { m.Result = new IntPtr(Win32Interop.HTTOPLEFT); return; }
                if (top && right) { m.Result = new IntPtr(Win32Interop.HTTOPRIGHT); return; }
                if (bottom && left) { m.Result = new IntPtr(Win32Interop.HTBOTTOMLEFT); return; }
                if (bottom && right) { m.Result = new IntPtr(Win32Interop.HTBOTTOMRIGHT); return; }
                if (left) { m.Result = new IntPtr(Win32Interop.HTLEFT); return; }
                if (right) { m.Result = new IntPtr(Win32Interop.HTRIGHT); return; }
                if (top) { m.Result = new IntPtr(Win32Interop.HTTOP); return; }
                if (bottom) { m.Result = new IntPtr(Win32Interop.HTBOTTOM); return; }
            }
        }

        base.WndProc(ref m);
    }

    private void CleanupOnce()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        CancelSlideAnimation();
        try { _taskbarWatchTimer.Stop(); _taskbarWatchTimer.Dispose(); } catch { }
        try { _dwmThrottleTimer.Stop(); _dwmThrottleTimer.Dispose(); } catch { }
        try { _configSaveDebounce.Stop(); _configSaveDebounce.Dispose(); } catch { }
        try { _saveBoundsDebounce.Stop(); _saveBoundsDebounce.Dispose(); } catch { }
        try { _slideTimer.Dispose(); } catch { }
        try { SaveFloatingGeometry(); } catch { }
        try { if (IsHandleCreated) Win32Interop.ClearBackdropCache(Handle); } catch { }
        try { _compositionBackdrop?.Dispose(); _compositionBackdrop = null; } catch { }
        try { if (_splashForm is { IsDisposed: false }) { _splashForm.Close(); _splashForm.Dispose(); } } catch { }
        try { if (_crashWindow is { IsDisposed: false }) { _crashWindow.Close(); _crashWindow.Dispose(); } } catch { }
        try { if (_settingsWindow is { IsDisposed: false }) { _settingsWindow.Close(); _settingsWindow.Dispose(); } } catch { }
        try { if (_appleLoginWindow is { IsDisposed: false }) { _appleLoginWindow.Close(); _appleLoginWindow.Dispose(); } } catch { }
        try { _tray.Dispose(); } catch { }
        try { _smtc.Dispose(); } catch { }
        try { _cacheService.Dispose(); } catch { }
        try { _lyricsCts?.Cancel(); _lyricsCts?.Dispose(); } catch { }
        try { _searchCts?.Cancel(); _searchCts?.Dispose(); } catch { }
        try { _autoCalibrator.Dispose(); } catch { }
        try { _formIcon?.Dispose(); } catch { }
    }

    private void ExitApplication()
    {
        CleanupOnce();
        Application.Exit();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        CleanupOnce();
    }
}
