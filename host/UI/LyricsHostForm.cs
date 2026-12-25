using System.Drawing;
using System.Text.Json;
using AppleMusicLyrics.Models;
using AppleMusicLyrics.Native;
using AppleMusicLyrics.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AppleMusicLyrics.UI;

public sealed class LyricsHostForm : Form
{
    private const int HotkeyToggleLock = 9001;
    private const int HotkeyDockLeft = 9002;
    private const int HotkeyDockRight = 9003;
    private const int HotkeyCycleBackdrop = 9004;
    private const int HotkeyToggleVisible = 9005;

    private const int ResizeBorderPx = 8;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly string[] BackdropCycleOrder = ["normal", "clear", "opaque", "blur", "acrylic"];

    private readonly ConfigStore _configStore;
    private readonly SmtcMediaService _smtc;
    private readonly AppleMusicCacheService _cacheService;
    private readonly LyricsPipelineService _pipeline;
    private readonly TrayIconManager _tray;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _saveBoundsDebounce;
    private readonly System.Windows.Forms.Timer _slideTimer;
    private readonly System.Diagnostics.Stopwatch _slideWatch = new();
    private Rectangle _slideStartRect;
    private Rectangle _slideTargetRect;
    private int _slideMonCenterX;
    private string _slideTargetSide = "right";
    private bool _slideMidpointFlipped;
    private const double SlideDurationMs = 340.0;

    private bool _webReady;
    private bool _applyingLayout;
    private LyricDocumentDto? _currentLyrics;
    private string _resolvingSongKey = string.Empty;
    private CancellationTokenSource? _lyricsCts;

    public LyricsHostForm(
        ConfigStore configStore,
        SmtcMediaService smtc,
        AppleMusicCacheService cacheService,
        LyricsPipelineService pipeline)
    {
        _configStore = configStore;
        _smtc = smtc;
        _cacheService = cacheService;
        _pipeline = pipeline;

        // Frameless transparent top-level container
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.Black; // Required with DwmExtendFrameIntoClientArea(-1) for true alpha
        MinimumSize = new Size(280, 320);
        Text = "Apple Music 桌面歌词";

        // Sync persisted AutoStart state with Windows registry
        _configStore.Current.AutoStart = AutoStartHelper.IsEnabled();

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

        Load += OnFormLoad;
        Shown += OnFormShown;
        ResizeEnd += (_, _) => SaveFloatingGeometry();
        LocationChanged += (_, _) => ScheduleSaveFloatingGeometry();
        SizeChanged += (_, _) =>
        {
            ScheduleSaveFloatingGeometry();
            if (IsHandleCreated) ApplyBackdropAndCorners();
        };
        FormClosing += OnFormClosing;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // ToolWindow hides from Alt+Tab clutter; keep WS_THICKFRAME off so Win11 doesn't add ugly white frame
            cp.ExStyle |= Win32Interop.WS_EX_TOOLWINDOW;
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // Fill client surface with GDI BLACKNESS (0x00000000, alpha=0) so DwmExtendFrameIntoClientArea(-1)
        // composites WebView2 transparent pixels with 100% pure transparency and zero dark bleed!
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

    private async void OnFormLoad(object? sender, EventArgs e)
    {
        ApplyLayoutGeometry();
        ApplyWindowModes();
        RegisterGlobalHotkeys();
        _tray.SyncState(_configStore.Current);

        // Background FileSystemWatcher silently upgrades to official Apple TTML if user opens lyrics panel later
        _cacheService.StartWatchingCache(OnAppleCacheFileChanged);

        // Start SMTC + lyrics resolution IN PARALLEL with WebView2 initialization so lyrics are ready on first paint!
        var smtcTask = _smtc.StartAsync();
        await InitWebViewAsync();
        await smtcTask;
    }

    private void OnFormShown(object? sender, EventArgs e)
    {
        // Re-apply DWM composition right after first show so Blur/Acrylic/Clear attach cleanly
        ApplyBackdropAndCorners();
        Win32Interop.SetTopMost(Handle, _configStore.Current.AlwaysOnTop);
        Win32Interop.SetClickThrough(Handle, _configStore.Current.ClickThrough);
    }

    private async Task InitWebViewAsync()
    {
        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AppleMusicLyrics",
            "WebView2"
        );
        Directory.CreateDirectory(userDataFolder);

        var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
        await _webView.EnsureCoreWebView2Async(env);
        // Re-assert transparent WebView2 background after CoreWebView2 initialization
        _webView.DefaultBackgroundColor = Color.Transparent;

        var core = _webView.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = true;
        core.Settings.IsZoomControlEnabled = false;

        core.WebMessageReceived += OnWebMessageReceived;

        // Serve production build from wwwroot via virtual HTTPS host (enables fetch('/dict/...') for kuromoji!)
        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var devUrl = Environment.GetEnvironmentVariable("AMLYRICS_DEV_URL");

        if (!string.IsNullOrWhiteSpace(devUrl))
        {
            core.Navigate(devUrl);
        }
        else if (Directory.Exists(wwwroot) && File.Exists(Path.Combine(wwwroot, "index.html")))
        {
            core.SetVirtualHostNameToFolderMapping(
                "app.amlyrics.local",
                wwwroot,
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

    // ==================== JS <-> C# BRIDGE ====================

    private void PostToFrontend(string type, object? payload)
    {
        if (!_webReady || IsDisposed) return;
        var json = JsonSerializer.Serialize(new { type, payload }, JsonOpts);
        void Send()
        {
            try
            {
                if (!IsDisposed && _webView.CoreWebView2 is not null)
                    _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
            catch { }
        }

        if (InvokeRequired) BeginInvoke(Send);
        else Send();
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string type = root.TryGetProperty("type", out var tEl) ? tEl.GetString() ?? "" : "";
            root.TryGetProperty("payload", out var payload);

            switch (type)
            {
                case "frontend-ready":
                    _webReady = true;
                    PushConfigToFrontend();
                    var snap = await _smtc.ForceRefreshAsync();
                    PostToFrontend("playback", snap);
                    if (_currentLyrics is not null)
                        PostToFrontend("lyrics", _currentLyrics);
                    else if (snap.HasSession && !string.IsNullOrWhiteSpace(snap.Title))
                        TriggerLyricsResolution(snap, forceRefresh: false);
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
                        }
                    }
                    break;

                case "update-config":
                    ApplyPartialConfig(payload);
                    break;

                case "adjust-offset":
                    if (payload.ValueKind == JsonValueKind.Object)
                    {
                        int delta = payload.TryGetProperty("deltaMs", out var dEl) ? dEl.GetInt32() : 0;
                        string scope = payload.TryGetProperty("scope", out var sEl) ? sEl.GetString() ?? "song" : "song";
                        bool reset = payload.TryGetProperty("reset", out var rEl) && rEl.GetBoolean();
                        AdjustOffset(delta, scope, reset);
                    }
                    break;

                case "toggle-click-through":
                    SetClickThrough(!_configStore.Current.ClickThrough);
                    break;

                case "refresh-lyrics":
                    if (_smtc.LastSnapshot.HasSession)
                    {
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
                        var cands = await _pipeline.ManualSearchAsync(kw, ar, _smtc.LastSnapshot.DurationMs, CancellationToken.None);
                        PostToFrontend("search-results", new { requestId = reqId, candidates = cands });
                    }
                    break;

                case "apply-candidate":
                    if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("candidate", out var cEl))
                    {
                        var cand = JsonSerializer.Deserialize<LyricSearchCandidate>(cEl.GetRawText(), JsonOpts);
                        bool transOnly = payload.TryGetProperty("translationOnly", out var toEl) && toEl.GetBoolean();
                        if (cand is not null)
                        {
                            var applied = await _pipeline.ApplyManualCandidateAsync(cand, transOnly, _smtc.LastSnapshot, _currentLyrics, CancellationToken.None);
                            if (applied is not null)
                            {
                                _currentLyrics = applied;
                                PostToFrontend("lyrics", applied);
                            }
                        }
                    }
                    break;

                case "close-app":
                    ExitApplication();
                    break;
            }
        }
        catch { }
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
        if (patch.TryGetProperty("activeArgb", out var argb) && argb.GetString() is string argbs)
        {
            cfg.SetActiveArgb(argbs); backdropChanged = true;
        }
        if (patch.TryGetProperty("normalColor", out var nc) && nc.GetString() is string ncs) { cfg.NormalColor = ncs; backdropChanged = true; }
        if (patch.TryGetProperty("clearColor", out var cc) && cc.GetString() is string ccs) { cfg.ClearColor = ccs; backdropChanged = true; }
        if (patch.TryGetProperty("opaqueColor", out var oc) && oc.GetString() is string ocs) { cfg.OpaqueColor = ocs; backdropChanged = true; }
        if (patch.TryGetProperty("blurColor", out var bc) && bc.GetString() is string bcs) { cfg.BlurColor = bcs; backdropChanged = true; }
        if (patch.TryGetProperty("acrylicColor", out var ac) && ac.GetString() is string acs) { cfg.AcrylicColor = acs; backdropChanged = true; }

        // v1.1: Force square corners (CornerRadius = 0) regardless of patch
        cfg.CornerRadius = 0;
        if (patch.TryGetProperty("animationMode", out var am) && am.GetString() is string ams && (ams == "fluid" || ams == "smooth"))
            cfg.AnimationMode = ams;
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
            cfg.GlobalOffsetMs = Math.Clamp(gov, -5000, 5000);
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
            cfg.GlobalOffsetMs = reset ? 0 : Math.Clamp(cfg.GlobalOffsetMs + deltaMs, -10000, 10000);
        }
        else if (!string.IsNullOrWhiteSpace(songKey))
        {
            int cur = cfg.SongOffsetsMs.TryGetValue(songKey, out var v) ? v : 0;
            int next = reset ? 0 : Math.Clamp(cur + deltaMs, -10000, 10000);
            if (next == 0) cfg.SongOffsetsMs.Remove(songKey);
            else cfg.SongOffsetsMs[songKey] = next;
        }

        _configStore.Save();
        PushConfigToFrontend();
    }

    private void PushConfigToFrontend() => PostToFrontend("config", _configStore.Current);

    // ==================== SMTC & LYRICS PIPELINE ====================

    private void OnSmtcSnapshotUpdated(PlaybackSnapshot snapshot)
    {
        PostToFrontend("playback", snapshot);
    }

    private void OnSmtcTrackChanged(PlaybackSnapshot snapshot)
    {
        // Immediately clear stale lyrics from previous track so UI reflects track switch at t=0ms
        _currentLyrics = new LyricDocumentDto
        {
            SongKey = snapshot.SongKey,
            PrimarySource = "none",
            StatusMessage = "正在并发检索歌词与译文…"
        };
        PostToFrontend("playback", snapshot);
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
                }
            }
            catch { }
        });
    }

    private void TriggerLyricsResolution(PlaybackSnapshot snapshot, bool forceRefresh)
    {
        if (!forceRefresh
            && !string.IsNullOrWhiteSpace(snapshot.SongKey)
            && string.Equals(_resolvingSongKey, snapshot.SongKey, StringComparison.OrdinalIgnoreCase)
            && _lyricsCts is { IsCancellationRequested: false })
        {
            return;
        }

        _resolvingSongKey = snapshot.SongKey;
        _lyricsCts?.Cancel();
        _lyricsCts = new CancellationTokenSource();
        var ct = _lyricsCts.Token;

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
            }
            catch (OperationCanceledException) { }
            catch { }
        }, ct);
    }

    // ==================== LAYOUT, DOCKING & SMOOTH SLIDE ANIMATION ====================

    private void ApplyLayoutGeometry(bool animate = false)
    {
        CancelSlideAnimation();
        var cfg = _configStore.Current;
        var screen = FindSavedOrPrimaryScreen(cfg.MonitorDeviceName);
        var work = screen.WorkingArea; // Uses SystemParametersInfo / MonitorInfo rcWork -> avoids Windows taskbar automatically!

        Rectangle target;
        string targetSide;

        if (cfg.LayoutMode == "dock-left" || cfg.LayoutMode == "dock-right")
        {
            double ratio = Math.Clamp(cfg.DockWidthPercent, 18.0, 35.0) / 100.0;
            int width = Math.Max(280, (int)Math.Round(work.Width * ratio));
            int height = work.Height;
            int x = cfg.LayoutMode == "dock-left" ? work.Left : work.Right - width;
            int y = work.Top;
            target = new Rectangle(x, y, width, height);
            targetSide = cfg.LayoutMode == "dock-left" ? "left" : "right";
        }
        else
        {
            int w = Math.Clamp(cfg.FloatingWidth, 300, Math.Max(400, work.Width));
            int h = Math.Clamp(cfg.FloatingHeight, 320, Math.Max(400, work.Height));
            int x = Math.Clamp(cfg.FloatingX, work.Left - w + 80, work.Right - 80);
            int y = Math.Clamp(cfg.FloatingY, work.Top, work.Bottom - 80);
            target = new Rectangle(x, y, w, h);
            int winCenter = x + w / 2;
            int monCenter = work.Left + work.Width / 2;
            targetSide = winCenter >= monCenter ? "right" : "left";
        }

        // Smooth ease-out slide when switching dock side while already visible on screen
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

    private void OnSlideAnimationTick(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            CancelSlideAnimation();
            return;
        }

        double rawT = Math.Clamp(_slideWatch.Elapsed.TotalMilliseconds / SlideDurationMs, 0.0, 1.0);
        // Apple-style easeOutQuart: brisk departure, ultra-smooth deceleration onto dock edge
        double inv = 1.0 - rawT;
        double ease = 1.0 - inv * inv * inv * inv;

        int curX = (int)Math.Round(_slideStartRect.X + (_slideTargetRect.X - _slideStartRect.X) * ease);
        int curY = (int)Math.Round(_slideStartRect.Y + (_slideTargetRect.Y - _slideStartRect.Y) * ease);
        int curW = (int)Math.Round(_slideStartRect.Width + (_slideTargetRect.Width - _slideStartRect.Width) * ease);
        int curH = (int)Math.Round(_slideStartRect.Height + (_slideTargetRect.Height - _slideStartRect.Height) * ease);

        bool sameSize = _slideStartRect.Width == _slideTargetRect.Width && _slideStartRect.Height == _slideTargetRect.Height;
        uint flags = Win32Interop.SWP_NOZORDER | Win32Interop.SWP_NOACTIVATE | (sameSize ? Win32Interop.SWP_NOSIZE : 0);
        Win32Interop.SetWindowPos(Handle, IntPtr.Zero, curX, curY, curW, curH, flags);

        // Flip lyric mirror alignment smoothly right as the window glides across screen center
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
            // Ensure exact pixel landing & final ScreenSide sync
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
        if (_applyingLayout || _configStore.Current.LayoutMode != "floating" || !Visible) return;
        if (UpdateScreenSideFromBounds())
        {
            PushConfigToFrontend();
        }
        _saveBoundsDebounce.Stop();
        _saveBoundsDebounce.Start();
    }

    private void SaveFloatingGeometry()
    {
        if (_applyingLayout || !IsHandleCreated) return;
        var cfg = _configStore.Current;
        var screen = Screen.FromHandle(Handle);
        cfg.MonitorDeviceName = screen.DeviceName;
        cfg.LastDpi = (int)Win32Interop.GetDpiForWindow(Handle);

        if (cfg.LayoutMode == "floating")
        {
            cfg.FloatingX = Left;
            cfg.FloatingY = Top;
            cfg.FloatingWidth = Width;
            cfg.FloatingHeight = Height;
        }
        _configStore.Save();
    }

    private void ApplyWindowModes()
    {
        var cfg = _configStore.Current;
        ApplyBackdropAndCorners();
        Win32Interop.SetTopMost(Handle, cfg.AlwaysOnTop);
        Win32Interop.SetClickThrough(Handle, cfg.ClickThrough);
    }

    private void ApplyBackdropAndCorners()
    {
        if (!IsHandleCreated) return;
        var cfg = _configStore.Current;
        Win32Interop.ApplyBackdrop(Handle, cfg.BackdropStyle, cfg.GetActiveArgb());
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
            _tray.ShowBalloon("鼠标穿透已锁定", "按 Ctrl+Alt+L 或右键托盘图标可解锁交互");
        }
    }

    // ==================== GLOBAL HOTKEYS & TRAY ====================

    private void RegisterGlobalHotkeys()
    {
        uint ctrlAlt = Win32Interop.MOD_CONTROL | Win32Interop.MOD_ALT | Win32Interop.MOD_NOREPEAT;
        Win32Interop.RegisterHotKey(Handle, HotkeyToggleLock, ctrlAlt, (uint)Keys.L);
        Win32Interop.RegisterHotKey(Handle, HotkeyDockLeft, ctrlAlt, (uint)Keys.Left);
        Win32Interop.RegisterHotKey(Handle, HotkeyDockRight, ctrlAlt, (uint)Keys.Right);
        Win32Interop.RegisterHotKey(Handle, HotkeyCycleBackdrop, ctrlAlt, (uint)Keys.B);
        Win32Interop.RegisterHotKey(Handle, HotkeyToggleVisible, ctrlAlt, (uint)Keys.H);
    }

    private void UnregisterGlobalHotkeys()
    {
        if (!IsHandleCreated) return;
        Win32Interop.UnregisterHotKey(Handle, HotkeyToggleLock);
        Win32Interop.UnregisterHotKey(Handle, HotkeyDockLeft);
        Win32Interop.UnregisterHotKey(Handle, HotkeyDockRight);
        Win32Interop.UnregisterHotKey(Handle, HotkeyCycleBackdrop);
        Win32Interop.UnregisterHotKey(Handle, HotkeyToggleVisible);
    }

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
        _tray.AnimationModeRequested += mode =>
        {
            _configStore.Current.AnimationMode = mode;
            _configStore.Save();
            _tray.SyncState(_configStore.Current);
            PushConfigToFrontend();
        };
        _tray.OpenSettingsRequested += () =>
        {
            if (!Visible) Visible = true;
            if (_configStore.Current.ClickThrough) SetClickThrough(false);
            Activate();
            PostToFrontend("open-settings", null);
        };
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

    private void CycleBackdropStyle()
    {
        int idx = Array.IndexOf(BackdropCycleOrder, _configStore.Current.BackdropStyle);
        string next = BackdropCycleOrder[(idx + 1) % BackdropCycleOrder.Length];
        _configStore.Current.BackdropStyle = next;
        _configStore.Save();
        ApplyBackdropAndCorners();
        _tray.SyncState(_configStore.Current);
        PushConfigToFrontend();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Win32Interop.WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            switch (id)
            {
                case HotkeyToggleLock:
                    SetClickThrough(!_configStore.Current.ClickThrough);
                    return;
                case HotkeyDockLeft:
                    _configStore.Current.LayoutMode = "dock-left";
                    _configStore.Save();
                    ApplyLayoutGeometry(animate: true);
                    _tray.SyncState(_configStore.Current);
                    PushConfigToFrontend();
                    return;
                case HotkeyDockRight:
                    _configStore.Current.LayoutMode = "dock-right";
                    _configStore.Save();
                    ApplyLayoutGeometry(animate: true);
                    _tray.SyncState(_configStore.Current);
                    PushConfigToFrontend();
                    return;
                case HotkeyCycleBackdrop:
                    CycleBackdropStyle();
                    return;
                case HotkeyToggleVisible:
                    Visible = !Visible;
                    return;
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
            var pt = PointToClient(new Point((int)(m.LParam.ToInt64() & 0xFFFF), (int)((m.LParam.ToInt64() >> 16) & 0xFFFF)));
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

    private void ExitApplication()
    {
        CancelSlideAnimation();
        _slideTimer.Dispose();
        SaveFloatingGeometry();
        UnregisterGlobalHotkeys();
        _tray.Dispose();
        _smtc.Dispose();
        _cacheService.Dispose();
        _lyricsCts?.Cancel();
        Application.Exit();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        CancelSlideAnimation();
        _slideTimer.Dispose();
        SaveFloatingGeometry();
        UnregisterGlobalHotkeys();
        _tray.Dispose();
        _smtc.Dispose();
        _cacheService.Dispose();
        _lyricsCts?.Cancel();
    }
}
