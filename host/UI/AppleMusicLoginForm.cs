using System.Drawing;
using System.Text.Json;
using System.Text.RegularExpressions;
using AppleMusicLyrics.Native;
using AppleMusicLyrics.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AppleMusicLyrics.UI;

/// <summary>
/// v1.3 Built-in WebView2 Apple Music One-Click Login Window (Section 2.2):
///   - Opens https://music.apple.com in an isolated WebView2 profile so the user logs in once.
///   - Passively observes amp-api Authorization Bearer JWT (developer token) and extracts the
///     `media-user-token` cookie + storefront region hint upon login, avoiding redundant 5MB downloads
///     and keeping requests indistinguishable from normal browser sessions.
///   - Supports thorough session sign-out (clearing all Apple cookies, profile storage, and on-disk
///     auth profile directory) so logging out never silently auto-logs back in.
/// </summary>
public sealed partial class AppleMusicLoginForm : Form
{
    private readonly WebView2 _webView;
    private readonly Panel _topBar;
    private readonly Label _hintBar;
    private readonly Button _clearSessionBtn;
    private readonly System.Windows.Forms.Timer _cookiePollTimer;
    private readonly bool _clearBeforeNavigate;
    private Icon? _windowIcon;
    private bool _captured;
    private bool _checking;
    private bool _clearingSession;
    private string? _capturedDevToken;

    /// <summary>
    /// Fired when a valid media-user-token is captured: (mediaUserToken, urlStorefront, developerToken).
    /// </summary>
    public event Action<string, string?, string?>? TokenCaptured;

    public static string AuthProfileDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AppleMusicLyrics",
        "WebView2AppleAuth"
    );

    private static string LogoutMarkerPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AppleMusicLyrics",
        "WebView2AppleAuth.logout-pending"
    );

    public AppleMusicLoginForm(bool clearExistingSession = false)
    {
        _clearBeforeNavigate = clearExistingSession;

        Text = "登录 Apple Music 账号（自动获取歌词授权）";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.Sizable;
        ShowInTaskbar = true;
        BackColor = Color.FromArgb(0x18, 0x18, 0x1C);

        float scale = DeviceDpi / 96f;
        if (scale < 0.75f || scale > 4f) scale = 1f;
        ClientSize = new Size((int)Math.Round(1020 * scale), (int)Math.Round(720 * scale));
        MinimumSize = new Size((int)Math.Round(760 * scale), (int)Math.Round(560 * scale));

        _windowIcon = TrayIconManager.LoadEmbeddedIcon("app.ico");
        if (_windowIcon is not null) Icon = _windowIcon;

        _topBar = new Panel
        {
            Dock = DockStyle.Top,
            Height = (int)Math.Round(38 * scale),
            BackColor = Color.FromArgb(0x20, 0x22, 0x2B),
            Padding = new Padding((int)Math.Round(12 * scale), (int)Math.Round(5 * scale), (int)Math.Round(10 * scale), (int)Math.Round(5 * scale))
        };

        _clearSessionBtn = new Button
        {
            Dock = DockStyle.Right,
            Width = (int)Math.Round(132 * scale),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(0x2B, 0x2E, 0x3A),
            ForeColor = Color.FromArgb(228, 232, 240),
            Font = new Font("Microsoft YaHei UI", 11.5f * scale, FontStyle.Regular, GraphicsUnit.Pixel),
            Text = "清除登录态 / 换号",
            Cursor = Cursors.Hand,
            TabStop = false
        };
        _clearSessionBtn.FlatAppearance.BorderColor = Color.FromArgb(0x42, 0x46, 0x56);
        _clearSessionBtn.FlatAppearance.BorderSize = 1;
        _clearSessionBtn.Click += async (_, _) => await ResetBuiltInSessionAndReloadAsync();

        _hintBar = new Label
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Transparent,
            ForeColor = Color.FromArgb(228, 232, 240),
            TextAlign = ContentAlignment.MiddleLeft,
            Font = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel),
            Text = "请在下方页面登录您的 Apple Music 账号；登录成功后将自动提取授权凭证与商店区并关闭窗口"
        };

        _topBar.Controls.Add(_hintBar);
        _topBar.Controls.Add(_clearSessionBtn);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(0x18, 0x18, 0x1C)
        };

        Controls.Add(_webView);
        Controls.Add(_topBar);

        _cookiePollTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _cookiePollTimer.Tick += async (_, _) => await TryInspectCookiesAsync();

        Load += OnFormLoad;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int dark = 1;
            Win32Interop.DwmSetWindowAttribute(Handle, Win32Interop.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch { }
    }

    /// <summary>
    /// Clears all stored Apple Music login state in the isolated WebView2 auth profile.
    /// Marks a logout-pending sentinel first so even if WebView2 child processes briefly lock files,
    /// the next login window is guaranteed to wipe all cookies/storage before navigating.
    /// </summary>
    public static async Task ClearStoredAuthSessionAsync()
    {
        try
        {
            string parentDir = Path.GetDirectoryName(AuthProfileDir)!;
            Directory.CreateDirectory(parentDir);
            File.WriteAllText(LogoutMarkerPath, DateTimeOffset.UtcNow.ToString("O"));
        }
        catch { }

        bool deleted = await TryDeleteProfileDirectoryWithRetryAsync();
        if (deleted)
        {
            TryDeleteFile(LogoutMarkerPath);
            AppLogger.Log("AppleMusicLoginForm: cleared WebView2AppleAuth profile directory completely.");
        }
        else
        {
            AppLogger.Log("AppleMusicLoginForm: WebView2AppleAuth partially locked; logout marker preserved for pre-navigation wipe.");
        }
    }

    private static async Task<bool> TryDeleteProfileDirectoryWithRetryAsync()
    {
        string dir = AuthProfileDir;
        if (!Directory.Exists(dir)) return true;

        int[] delaysMs = [0, 180, 400, 750];
        foreach (int delay in delaysMs)
        {
            if (delay > 0) await Task.Delay(delay);
            try
            {
                if (!Directory.Exists(dir)) return true;
                Directory.Delete(dir, recursive: true);
                if (!Directory.Exists(dir)) return true;
            }
            catch
            {
                // WebView2 helper process may still be shutting down; retry briefly
            }
        }
        return !Directory.Exists(dir);
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>
    /// Signs out the live WebView2 instance (if currently open) and closes the window cleanly.
    /// </summary>
    public async Task SignOutAndCloseAsync()
    {
        _captured = true;
        _clearingSession = true;
        _cookiePollTimer.Stop();

        try
        {
            if (!IsDisposed && _webView.CoreWebView2 is CoreWebView2 core)
            {
                await WipeCoreWebViewSessionAsync(core);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"AppleMusicLoginForm.SignOutAndCloseAsync warning: {ex.Message}");
        }

        if (!IsDisposed)
        {
            try { Close(); } catch { }
        }
    }

    private static async Task WipeCoreWebViewSessionAsync(CoreWebView2 core)
    {
        try { core.CookieManager.DeleteAllCookies(); } catch { }
        try
        {
            await core.Profile.ClearBrowsingDataAsync(
                CoreWebView2BrowsingDataKinds.Cookies
                | CoreWebView2BrowsingDataKinds.LocalStorage
                | CoreWebView2BrowsingDataKinds.IndexedDb
                | CoreWebView2BrowsingDataKinds.CacheStorage
                | CoreWebView2BrowsingDataKinds.DiskCache
                | CoreWebView2BrowsingDataKinds.AllDomStorage
                | CoreWebView2BrowsingDataKinds.PasswordAutosave
                | CoreWebView2BrowsingDataKinds.GeneralAutofill
                | CoreWebView2BrowsingDataKinds.BrowsingHistory
            );
        }
        catch
        {
            try { await core.Profile.ClearBrowsingDataAsync(); } catch { }
        }
    }

    private async Task ResetBuiltInSessionAndReloadAsync()
    {
        if (IsDisposed || _clearingSession) return;
        _clearingSession = true;
        _captured = false;
        _capturedDevToken = null;
        _cookiePollTimer.Stop();

        try
        {
            _clearSessionBtn.Enabled = false;
            _topBar.BackColor = Color.FromArgb(0x20, 0x22, 0x2B);
            _hintBar.Text = "正在退出内置账号并清理登录凭证…";

            if (_webView.CoreWebView2 is CoreWebView2 core)
            {
                core.Stop();
                await WipeCoreWebViewSessionAsync(core);
                TryDeleteFile(LogoutMarkerPath);
                core.Navigate("https://music.apple.com/");
            }

            if (!IsDisposed)
            {
                _hintBar.Text = "已清除内置账号，请在下方重新登录您的 Apple Music 账号";
                _cookiePollTimer.Start();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log($"AppleMusicLoginForm.ResetBuiltInSessionAndReloadAsync error: {ex.Message}");
        }
        finally
        {
            _clearingSession = false;
            if (!IsDisposed) _clearSessionBtn.Enabled = true;
        }
    }

    private async void OnFormLoad(object? sender, EventArgs e)
    {
        try
        {
            bool shouldWipeSession = _clearBeforeNavigate || File.Exists(LogoutMarkerPath);
            if (shouldWipeSession)
            {
                _hintBar.Text = "正在清理上一次登录残留，准备全新登录会话…";
                // Try deleting the directory before starting WebView2 (fastest & cleanest path)
                bool deleted = await TryDeleteProfileDirectoryWithRetryAsync();
                if (IsDisposed) return;
                if (deleted)
                {
                    TryDeleteFile(LogoutMarkerPath);
                    shouldWipeSession = false;
                }
            }

            string authProfileDir = AuthProfileDir;
            Directory.CreateDirectory(authProfileDir);

            var env = await CoreWebView2Environment.CreateAsync(null, authProfileDir);
            if (IsDisposed) return;

            await _webView.EnsureCoreWebView2Async(env);
            if (IsDisposed) return;

            var core = _webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;

            // Guaranteed pre-navigation wipe if the directory couldn't be physically removed earlier
            if (shouldWipeSession)
            {
                await WipeCoreWebViewSessionAsync(core);
                TryDeleteFile(LogoutMarkerPath);
                AppLogger.Log("AppleMusicLoginForm: wiped residual WebView2 auth session prior to navigation.");
            }

            // Passively observe amp-api requests to capture the real Apple Developer Bearer JWT
            // with zero extra requests and identical browser proxy/network path
            core.AddWebResourceRequestedFilter("https://amp-api.music.apple.com/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter("https://amp-api-edge.music.apple.com/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += OnWebResourceRequested;

            core.NavigationCompleted += async (_, _) => await TryInspectCookiesAsync();

            if (!IsDisposed)
            {
                _hintBar.Text = "请在下方页面登录您的 Apple Music 账号；登录成功后将自动提取授权凭证与商店区并关闭窗口";
            }

            _cookiePollTimer.Start();
            core.Navigate("https://music.apple.com/");
        }
        catch (Exception ex)
        {
            AppLogger.Log($"AppleMusicLoginForm init error: {ex.Message}");
            if (!IsDisposed)
                _hintBar.Text = "无法加载内置浏览器，请改用设置窗口中的手动粘贴方式";
        }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_capturedDevToken) && e.Request.Headers.Contains("Authorization"))
            {
                string auth = e.Request.Headers.GetHeader("Authorization");
                if (!string.IsNullOrWhiteSpace(auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                {
                    string jwt = auth["Bearer ".Length..].Trim();
                    if (AppleMusicApiService.IsValidAppleDeveloperJwt(jwt, out _))
                    {
                        _capturedDevToken = jwt;
                        AppLogger.Log("AppleMusicLoginForm: passively captured Apple Developer JWT from amp-api request.");
                    }
                }
            }
        }
        catch { }
    }

    private async Task TryInspectCookiesAsync()
    {
        if (_captured || _checking || _clearingSession || IsDisposed || _webView.CoreWebView2 is null) return;
        _checking = true;
        try
        {
            var core = _webView.CoreWebView2;
            var cookies = await core.CookieManager.GetCookiesAsync("https://music.apple.com");
            var mut = cookies.FirstOrDefault(c =>
                string.Equals(c.Name, "media-user-token", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(c.Value)
                && c.Value.Trim().Length > 20);

            if (mut is not null)
            {
                _captured = true;
                _cookiePollTimer.Stop();

                if (!IsDisposed)
                {
                    _topBar.BackColor = Color.FromArgb(0x16, 0x52, 0x35);
                    _hintBar.Text = "已检测到 Apple Music 登录凭证，正在同步开发者令牌与商店区…";
                }

                // If amp-api hasn't fired yet, try reading MusicKit's loaded developerToken directly (read-only)
                if (string.IsNullOrWhiteSpace(_capturedDevToken))
                {
                    _capturedDevToken = await TryReadDeveloperTokenFromPageAsync(core);
                }
                if (string.IsNullOrWhiteSpace(_capturedDevToken))
                {
                    // Brief wait for the authenticated page to fire its first amp-api request
                    for (int i = 0; i < 6 && string.IsNullOrWhiteSpace(_capturedDevToken) && !IsDisposed; i++)
                    {
                        await Task.Delay(250);
                    }
                }

                string? urlStorefront = ExtractStorefrontFromUrl(core.Source);
                TokenCaptured?.Invoke(mut.Value.Trim(), urlStorefront, _capturedDevToken);

                await Task.Delay(350);
                if (!IsDisposed) Close();
            }
        }
        catch { }
        finally
        {
            _checking = false;
        }
    }

    private static async Task<string?> TryReadDeveloperTokenFromPageAsync(CoreWebView2 core)
    {
        try
        {
            const string script = """
                (() => {
                  try {
                    if (window.MusicKit && typeof window.MusicKit.getInstance === 'function') {
                      const inst = window.MusicKit.getInstance();
                      if (inst && typeof inst.developerToken === 'string' && inst.developerToken.length > 40) {
                        return inst.developerToken;
                      }
                    }
                  } catch {}
                  return '';
                })();
                """;
            string raw = await core.ExecuteScriptAsync(script);
            if (string.IsNullOrWhiteSpace(raw) || raw == "null") return null;
            string? candidate = JsonSerializer.Deserialize<string>(raw);
            if (AppleMusicApiService.IsValidAppleDeveloperJwt(candidate, out _))
            {
                AppLogger.Log("AppleMusicLoginForm: extracted Apple Developer JWT from MusicKit instance.");
                return candidate!.Trim();
            }
        }
        catch { }
        return null;
    }

    private static string? ExtractStorefrontFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var m = StorefrontUrlRegex().Match(url);
        return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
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
        if (disposing)
        {
            try { _cookiePollTimer.Stop(); _cookiePollTimer.Dispose(); } catch { }
            try { _windowIcon?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }

    [GeneratedRegex(@"^https://(?:beta\.)?music\.apple\.com/([a-z]{2})(?:/|$|\?)", RegexOptions.IgnoreCase)]
    private static partial Regex StorefrontUrlRegex();
}
