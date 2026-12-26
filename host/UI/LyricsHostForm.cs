using System.Diagnostics;
using System.Drawing;
using System.IO.Compression;
using System.Reflection;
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
    private readonly System.Windows.Forms.Timer _slideTimer;
    private readonly System.Diagnostics.Stopwatch _slideWatch = new();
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
    private SplashScreenForm? _splashForm;
    private bool _splashFinished;

    private bool _webReady;
    private bool _applyingLayout;
    private bool _cleanedUp;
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
        // Start hidden (Opacity=0) during 3-second Splash Screen so main lyrics window never flashes early
        Opacity = 0.0;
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
            if (IsHandleCreated && !_applyingLayout) ApplyBackdropAndCorners();
        };
        FormClosing += OnFormClosing;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Win32Interop.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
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

            ApplyLayoutGeometry();
            // Keep main window non-interactive & completely invisible until splash completes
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
                Opacity = 1.0;
                ApplyBackdropAndCorners();
                Win32Interop.SetTopMost(Handle, _configStore.Current.AlwaysOnTop);
                Win32Interop.SetClickThrough(Handle, _configStore.Current.ClickThrough);

                // Sync freshest SMTC timestamp + resolved lyrics right at reveal, then force frontend re-measure & 50% snap
                PostToAllFrontends("playback", revealSnap);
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

                // v1.5 Check if previous session ended with a backend crash report
                var pendingCrash = AppLogger.TryReadPendingCrashReport();
                if (pendingCrash is not null)
                {
                    PostToAllFrontends("pending-crash-report", pendingCrash);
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
            if (!IsDisposed) Opacity = 1.0;
        }
    }

    private void OnFormShown(object? sender, EventArgs e)
    {
        if (!_splashFinished) return;
        try
        {
            ApplyBackdropAndCorners();
            Win32Interop.SetTopMost(Handle, _configStore.Current.AlwaysOnTop);
            Win32Interop.SetClickThrough(Handle, _configStore.Current.ClickThrough);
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

        _sharedWebEnv = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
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

        if (_settingsWindow is not null && !_settingsWindow.IsDisposed)
        {
            _settingsWindow.BringToForeground();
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
        _settingsWindow.FormClosed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.BringToForeground();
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
                    logsDir = AppLogger.LogsDirectory
                }
            }, JsonOpts));
            _settingsWindow.PostJson(JsonSerializer.Serialize(new { type = "update-state", payload = _updateService.LastResult }, JsonOpts));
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

        if (_appleLoginWindow is not null && !_appleLoginWindow.IsDisposed)
        {
            _appleLoginWindow.BringToForeground();
            return;
        }

        // When currently logged out, force-clear any stale WebView2 Apple auth session so
        // reopening the login window never silently auto-logs back into the previous account.
        bool clearExistingSession = !_appleApi.HasUserToken;
        _appleLoginWindow = new AppleMusicLoginForm(clearExistingSession);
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
        _appleLoginWindow.BringToForeground();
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
                        logsDir = AppLogger.LogsDirectory
                    });
                    PostToAllFrontends("update-state", _updateService.LastResult);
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
                    if (!_configStore.Current.ClickThrough && _configStore.Current.LayoutMode == "floating")
                    {
                        string edge = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("edge", out var eEl)
                            ? eEl.GetString() ?? "" : "";
                        int ht = edge switch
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
                        };
                        if (ht != 0)
                        {
                            Win32Interop.ReleaseCapture();
                            Win32Interop.SendMessage(Handle, Win32Interop.WM_NCLBUTTONDOWN, new IntPtr(ht), IntPtr.Zero);
                            SaveFloatingGeometry();
                        }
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
        bool layoutModeChanged = false;
        bool layoutChanged = false;
        bool backdropChanged = false;
        bool topMostChanged = false;
        bool clickThroughChanged = false;

        if (patch.TryGetProperty("layoutMode", out var lm) && lm.GetString() is string lms)
        {
            if (cfg.LayoutMode != lms) { cfg.LayoutMode = lms; layoutChanged = true; layoutModeChanged = true; }
        }
        if (patch.TryGetProperty("dockWidthPercent", out var dwp) && dwp.TryGetDouble(out var dwv))
        {
            cfg.DockWidthPercent = Math.Clamp(dwv, 18.0, 35.0);
            if (cfg.LayoutMode != "floating") layoutChanged = true;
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
            cfg.BackdropStyle = bss; backdropChanged = true;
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
                cfg.BlurStrength = clampedStrength;
                if (cfg.BackdropStyle == "blur") backdropChanged = true;
            }
        }

        cfg.CornerRadius = 0;
        if (patch.TryGetProperty("animationMode", out var am) && am.GetString() is string ams && (ams == "fluid" || ams == "smooth"))
            cfg.AnimationMode = ams;
        if (patch.TryGetProperty("frameRateMode", out var frm) && frm.TryGetInt32(out var frmv) && (frmv == 60 || frmv == 120))
            cfg.FrameRateMode = frmv;
        if (patch.TryGetProperty("autoCheckUpdates", out var acu) && acu.ValueKind is JsonValueKind.True or JsonValueKind.False)
            cfg.AutoCheckUpdates = acu.GetBoolean();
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
        if (patch.TryGetProperty("textAlign", out var ta) && ta.GetString() is string tas)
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

        _configStore.Save();
        if (layoutChanged) ApplyLayoutGeometry(animate: layoutModeChanged);
        if (backdropChanged) ApplyBackdropAndCorners();
        if (topMostChanged) Win32Interop.SetTopMost(Handle, cfg.AlwaysOnTop);
        if (clickThroughChanged) Win32Interop.SetClickThrough(Handle, cfg.ClickThrough);

        _tray.SyncState(cfg);
        PushConfigToFrontend();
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
        try { _searchCts?.Cancel(); } catch { }
        _autoCalibrator.StopSession();
        int songOff = !string.IsNullOrWhiteSpace(snapshot.SongKey)
            && _configStore.Current.SongOffsetsMs.TryGetValue(snapshot.SongKey, out var v) ? v : 0;
        _autoCalibrator.UpdatePlaybackState(snapshot, _configStore.Current.GlobalOffsetMs, songOff);

        _currentLyrics = new LyricDocumentDto
        {
            SongKey = snapshot.SongKey,
            PrimarySource = "none",
            IsFinal = false,
            StatusMessage = "正在并发检索歌词与译文…"
        };
        PostToAllFrontends("playback", snapshot);
        PostToFrontend("lyrics", _currentLyrics);
        TriggerLyricsResolution(snapshot, forceRefresh: false);
    }

    private void OnAppleCacheFileChanged()
    {
        var snap = _smtc.LastSnapshot;
        if (!snap.HasSession || string.IsNullOrWhiteSpace(snap.Title)) return;

        _ = Task.Run(async () =>
        {
            try
            {
                var upgraded = await _pipeline.TrySilentCacheUpgradeAsync(snap, _currentLyrics, CancellationToken.None);
                if (upgraded is not null && string.Equals(upgraded.SongKey, _smtc.LastSnapshot.SongKey, StringComparison.OrdinalIgnoreCase))
                {
                    _currentLyrics = upgraded;
                    PostToFrontend("lyrics", upgraded);
                    PushCacheStatsToFrontend();
                }
            }
            catch { }
        });
    }

    private void TriggerLyricsResolution(PlaybackSnapshot snapshot, bool forceRefresh)
    {
        if (!forceRefresh
            && _isResolving
            && !string.IsNullOrWhiteSpace(snapshot.SongKey)
            && string.Equals(_resolvingSongKey, snapshot.SongKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _resolvingSongKey = snapshot.SongKey;
        _isResolving = true;
        try { _lyricsCts?.Cancel(); } catch { }
        var localCts = new CancellationTokenSource();
        _lyricsCts = localCts;
        var ct = localCts.Token;

        _ = Task.Run(async () =>
        {
            try
            {
                var doc = await _pipeline.ResolveLyricsAsync(
                    snapshot,
                    forceRefresh,
                    progressive =>
                    {
                        if (!ct.IsCancellationRequested)
                        {
                            _currentLyrics = progressive;
                            PostToFrontend("lyrics", progressive);
                        }
                    },
                    ct
                );

                if (ct.IsCancellationRequested) return;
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

    // ==================== LAYOUT, DOCKING & CUBIC-BEZIER SLIDE ANIMATION ====================

    private void ApplyLayoutGeometry(bool animate = false)
    {
        CancelSlideAnimation();
        var cfg = _configStore.Current;
        var screen = FindSavedOrPrimaryScreen(cfg.MonitorDeviceName);
        var work = screen.WorkingArea;

        Rectangle target;
        string targetSide;

        if (cfg.LayoutMode == "dock-left" || cfg.LayoutMode == "dock-right")
        {
            double ratio = Math.Clamp(cfg.DockWidthPercent, 18.0, 35.0) / 100.0;
            int width = Math.Max(260, (int)Math.Round(work.Width * ratio));
            int height = work.Height;
            int x = cfg.LayoutMode == "dock-left" ? work.Left : work.Right - width;
            int y = work.Top;
            target = new Rectangle(x, y, width, height);
            targetSide = cfg.LayoutMode == "dock-left" ? "left" : "right";
        }
        else
        {
            int w = Math.Clamp(cfg.FloatingWidth, 260, Math.Max(400, work.Width));
            int h = Math.Clamp(cfg.FloatingHeight, 240, Math.Max(400, work.Height));
            int x = Math.Clamp(cfg.FloatingX, work.Left - w + 80, work.Right - 80);
            int y = Math.Clamp(cfg.FloatingY, work.Top, work.Bottom - 80);
            target = new Rectangle(x, y, w, h);
            int winCenter = x + w / 2;
            int monCenter = work.Left + work.Width / 2;
            targetSide = winCenter >= monCenter ? "right" : "left";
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
            _slideMonCenterX = work.Left + work.Width / 2;
            _slideTargetSide = targetSide;
            _slideMidpointFlipped = cfg.ScreenSide == targetSide;
            _slideWatch.Restart();
            _slideTimer.Start();
            return;
        }

        _applyingLayout = true;
        try
        {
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
        if (_applyingLayout || _configStore.Current.LayoutMode != "floating" || !Visible || _cleanedUp) return;
        if (UpdateScreenSideFromBounds())
        {
            PushConfigToFrontend();
        }
        _saveBoundsDebounce.Stop();
        _saveBoundsDebounce.Start();
    }

    private void SaveFloatingGeometry()
    {
        if (_applyingLayout || !IsHandleCreated || IsDisposed || _cleanedUp) return;
        try
        {
            var cfg = _configStore.Current;
            var screen = Screen.FromHandle(Handle);
            cfg.MonitorDeviceName = screen.DeviceName;
            cfg.LastDpi = (int)Win32Interop.GetDpiForWindow(Handle);

            if (cfg.LayoutMode == "floating")
            {
                cfg.FloatingX = Left;
                cfg.FloatingY = Top;
                cfg.FloatingWidth = Math.Max(260, Width);
                cfg.FloatingHeight = Math.Max(240, Height);
            }
            _configStore.Save();
        }
        catch { }
    }

    private void ApplyWindowModes()
    {
        if (!IsHandleCreated || IsDisposed) return;
        var cfg = _configStore.Current;
        ApplyBackdropAndCorners();
        Win32Interop.SetTopMost(Handle, cfg.AlwaysOnTop);
        Win32Interop.SetClickThrough(Handle, cfg.ClickThrough);
    }

    private void ApplyBackdropAndCorners()
    {
        if (!IsHandleCreated || IsDisposed || _cleanedUp) return;
        var cfg = _configStore.Current;
        Win32Interop.ApplyBackdrop(Handle, cfg.BackdropStyle, cfg.GetEffectiveArgb(), cfg.BlurStrength);
        if (_webView.CoreWebView2 is not null)
        {
            _webView.DefaultBackgroundColor = Color.Transparent;
        }
    }

    private void SetClickThrough(bool enable)
    {
        _configStore.Current.ClickThrough = enable;
        _configStore.Save();
        Win32Interop.SetClickThrough(Handle, enable);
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
            Win32Interop.SetTopMost(Handle, _configStore.Current.AlwaysOnTop);
            _tray.SyncState(_configStore.Current);
            PushConfigToFrontend();
        };
        _tray.ToggleVisibilityRequested += () =>
        {
            Visible = !Visible;
            if (Visible)
            {
                ApplyBackdropAndCorners();
                Win32Interop.SetTopMost(Handle, _configStore.Current.AlwaysOnTop);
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
            ApplyBackdropAndCorners();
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
            if (_configStore.Current.LayoutMode != "floating")
            {
                BeginInvoke(() => ApplyLayoutGeometry(animate: false));
            }
        }
        else if (m.Msg == Win32Interop.WM_NCHITTEST && !_configStore.Current.ClickThrough && _configStore.Current.LayoutMode == "floating")
        {
            int x = unchecked((short)(m.LParam.ToInt64() & 0xFFFF));
            int y = unchecked((short)((m.LParam.ToInt64() >> 16) & 0xFFFF));
            var pt = PointToClient(new Point(x, y));
            bool left = pt.X <= ResizeBorderPx;
            bool right = pt.X >= Width - ResizeBorderPx;
            bool top = pt.Y <= ResizeBorderPx;
            bool bottom = pt.Y >= Height - ResizeBorderPx;

            if (top && left) { m.Result = new IntPtr(Win32Interop.HTTOPLEFT); return; }
            if (top && right) { m.Result = new IntPtr(Win32Interop.HTTOPRIGHT); return; }
            if (bottom && left) { m.Result = new IntPtr(Win32Interop.HTBOTTOMLEFT); return; }
            if (bottom && right) { m.Result = new IntPtr(Win32Interop.HTBOTTOMRIGHT); return; }
            if (left) { m.Result = new IntPtr(Win32Interop.HTLEFT); return; }
            if (right) { m.Result = new IntPtr(Win32Interop.HTRIGHT); return; }
            if (top) { m.Result = new IntPtr(Win32Interop.HTTOP); return; }
            if (bottom) { m.Result = new IntPtr(Win32Interop.HTBOTTOM); return; }
        }

        base.WndProc(ref m);
    }

    private void CleanupOnce()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        CancelSlideAnimation();
        try { _saveBoundsDebounce.Stop(); _saveBoundsDebounce.Dispose(); } catch { }
        try { _slideTimer.Dispose(); } catch { }
        try { SaveFloatingGeometry(); } catch { }
        try { if (_splashForm is { IsDisposed: false }) { _splashForm.Close(); _splashForm.Dispose(); } } catch { }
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
