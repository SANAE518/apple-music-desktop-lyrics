using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using AppleMusicLyrics.Native;
using AppleMusicLyrics.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AppleMusicLyrics.UI;

/// <summary>
/// v1.3 Independent Native Desktop Settings Window (Chrome-style unified embedded titlebar):
///   - Borderless (FormBorderStyle.None) with Win11 native rounded corners (DWMWCP_ROUND) exclusively for settings;
///     the main lyrics overlay remains strictly square (DWMWCP_DONOTROUND + border-radius: 0).
///   - Hosts the 44px embedded custom topbar (icon + categorized tabs + drag hotzone + sync pill + custom window controls).
///   - Single-instance managed by LyricsHostForm; shares the same CoreWebView2Environment and syncs state in real time.
/// </summary>
public sealed class SettingsWindowForm : Form
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly WebView2 _webView;
    private readonly string? _wwwrootDir;
    private readonly string? _devUrl;
    private readonly CoreWebView2Environment? _sharedEnv;
    private Icon? _windowIcon;
    private bool _webReady;
    private bool _disposed;
    private Point _dragAnchorCursor;
    private Point _dragAnchorLocation;

    private const int CS_DROPSHADOW = 0x00020000;

    public event Action<string>? RawWebMessageReceived;
    public event Action? SettingsWebReady;

    public SettingsWindowForm(CoreWebView2Environment? sharedEnv, string? wwwrootDir, string? devUrl)
    {
        _sharedEnv = sharedEnv;
        _wwwrootDir = wwwrootDir;
        _devUrl = devUrl;

        Text = "设置 — Apple Music 桌面歌词";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.None;
        MinimizeBox = true;
        MaximizeBox = true;
        ShowInTaskbar = true;
        BackColor = Color.FromArgb(0x18, 0x1A, 0x1F);
        DoubleBuffered = true;

        float scale = DeviceDpi / 96f;
        if (scale < 0.75f || scale > 4f) scale = 1f;
        ClientSize = new Size((int)Math.Round(820 * scale), (int)Math.Round(600 * scale));
        MinimumSize = new Size((int)Math.Round(640 * scale), (int)Math.Round(480 * scale));

        _windowIcon = TrayIconManager.LoadEmbeddedIcon("app.ico");
        if (_windowIcon is not null) Icon = _windowIcon;

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(0x18, 0x1A, 0x1F)
        };
        Controls.Add(_webView);

        Load += OnFormLoad;
        Resize += (_, _) => PostWindowState();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= CS_DROPSHADOW;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32Interop.ApplySettingsWindowFrame(Handle);
    }

    private void PostWindowState()
    {
        if (!_webReady || _disposed || IsDisposed) return;
        string json = JsonSerializer.Serialize(new
        {
            type = "settings-window-state",
            payload = new
            {
                maximized = WindowState == FormWindowState.Maximized
            }
        }, JsonOpts);
        PostJson(json);
    }

    public void MinimizeWindow()
    {
        if (IsDisposed) return;
        WindowState = FormWindowState.Minimized;
        PostWindowState();
    }

    public void ToggleMaximizeWindow()
    {
        if (IsDisposed) return;
        if (WindowState == FormWindowState.Maximized)
        {
            WindowState = FormWindowState.Normal;
        }
        else
        {
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
            WindowState = FormWindowState.Maximized;
        }
        PostWindowState();
    }

    public void BeginSystemDrag()
    {
        if (IsDisposed || WindowState != FormWindowState.Normal) return;
        try
        {
            _dragAnchorCursor = Cursor.Position;
            _dragAnchorLocation = Location;
        }
        catch { }
    }

    public void MoveSystemDrag()
    {
        if (IsDisposed || WindowState != FormWindowState.Normal) return;
        try
        {
            var cur = Cursor.Position;
            int dx = cur.X - _dragAnchorCursor.X;
            int dy = cur.Y - _dragAnchorCursor.Y;
            Location = new Point(_dragAnchorLocation.X + dx, _dragAnchorLocation.Y + dy);
        }
        catch { }
    }

    public void BeginSystemResize(string edge)
    {
        if (IsDisposed || WindowState != FormWindowState.Normal) return;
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
        if (ht == 0) return;
        try
        {
            Win32Interop.ReleaseCapture();
            Win32Interop.SendMessage(Handle, Win32Interop.WM_NCLBUTTONDOWN, new IntPtr(ht), IntPtr.Zero);
        }
        catch { }
    }

    private async void OnFormLoad(object? sender, EventArgs e)
    {
        try
        {
            var env = _sharedEnv;
            if (env is null)
            {
                var userDataFolder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "AppleMusicLyrics",
                    "WebView2"
                );
                Directory.CreateDirectory(userDataFolder);
                env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            }

            if (IsDisposed) return;
            await _webView.EnsureCoreWebView2Async(env);
            if (IsDisposed) return;

            var core = _webView.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = true;
            core.Settings.IsZoomControlEnabled = false;

            core.WebMessageReceived += (_, args) =>
            {
                if (_disposed || IsDisposed) return;
                string json = args.WebMessageAsJson;
                if (json.Contains("\"settings-ready\"", StringComparison.Ordinal))
                {
                    _webReady = true;
                    SettingsWebReady?.Invoke();
                    PostWindowState();
                    return;
                }

                if (TryHandleWindowCommand(json))
                    return;

                RawWebMessageReceived?.Invoke(json);
            };

            if (!string.IsNullOrWhiteSpace(_devUrl))
            {
                string sep = _devUrl.Contains('?') ? "&" : "?";
                core.Navigate($"{_devUrl}{sep}view=settings");
            }
            else if (!string.IsNullOrWhiteSpace(_wwwrootDir) && File.Exists(Path.Combine(_wwwrootDir, "index.html")))
            {
                core.SetVirtualHostNameToFolderMapping(
                    "app.amlyrics.local",
                    _wwwrootDir,
                    CoreWebView2HostResourceAccessKind.Allow
                );
                core.Navigate("https://app.amlyrics.local/index.html?view=settings");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"SettingsWindowForm init failed: {ex.Message}");
        }
    }

    private bool TryHandleWindowCommand(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
                return false;

            string? cmd = typeEl.GetString();
            switch (cmd)
            {
                case "settings-window-minimize":
                    BeginInvoke(MinimizeWindow);
                    return true;
                case "settings-window-toggle-maximize":
                    BeginInvoke(ToggleMaximizeWindow);
                    return true;
                case "settings-window-close":
                    BeginInvoke(() => { if (!IsDisposed) Close(); });
                    return true;
                case "settings-window-drag":
                case "settings-window-drag-begin":
                    BeginSystemDrag();
                    return true;
                case "settings-window-drag-move":
                    MoveSystemDrag();
                    return true;
                case "settings-window-resize":
                    string edge = doc.RootElement.TryGetProperty("payload", out var pl)
                        && pl.ValueKind == JsonValueKind.Object
                        && pl.TryGetProperty("edge", out var eEl)
                        ? eEl.GetString() ?? ""
                        : "";
                    BeginSystemResize(edge);
                    return true;
                default:
                    return false;
            }
        }
        catch
        {
            return false;
        }
    }

    public void PostJson(string json)
    {
        if (!_webReady || _disposed || IsDisposed) return;

        void Send()
        {
            try
            {
                if (!_disposed && !IsDisposed && _webView.CoreWebView2 is not null)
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

    public void BringToForeground(IntPtr lyricsHwnd = default, bool matchTopMost = false)
    {
        try
        {
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            if (!Visible) Show();
            TopMost = matchTopMost;
            if (IsHandleCreated)
            {
                Win32Interop.EnforceWindowAbove(Handle, lyricsHwnd, matchTopMost, activate: true);
            }
            BringToFront();
            Activate();
        }
        catch { }
    }

    public void SyncZOrderAbove(IntPtr lyricsHwnd, bool matchTopMost)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            TopMost = matchTopMost;
            Win32Interop.EnforceWindowAbove(Handle, lyricsHwnd, matchTopMost, activate: false);
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        _disposed = true;
        if (disposing)
        {
            try { _windowIcon?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
