using System.Drawing;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AppleMusicLyrics.UI;

/// <summary>
/// Optional one-click Apple Music web sign-in window that automatically captures the
/// `media-user-token` cookie from music.apple.com for direct official syllable-lyrics API access.
/// </summary>
public sealed class AppleLoginForm : Form
{
    private readonly WebView2 _webView;
    private readonly Label _hint;
    private readonly System.Windows.Forms.Timer _cookiePoll;
    private bool _captured;

    public string? CapturedMediaUserToken { get; private set; }

    public AppleLoginForm()
    {
        Text = "登录 Apple Music 以自动获取歌词凭证";
        Width = 980;
        Height = 720;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        Icon = TrayIconManager.LoadEmbeddedIcon("app.ico") ?? Icon;

        _hint = new Label
        {
            Dock = DockStyle.Top,
            Height = 36,
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.FromArgb(24, 24, 30),
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 9.5f),
            Text = "请在下方登录您的 Apple 账号；登录成功后将自动提取 media-user-token 并关闭此窗口（凭证仅保存在本机）。"
        };

        _webView = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(_webView);
        Controls.Add(_hint);

        _cookiePoll = new System.Windows.Forms.Timer { Interval = 1500 };
        _cookiePoll.Tick += async (_, _) => await TryReadCookieAsync();

        Load += OnLoadAsync;
        FormClosing += (_, _) => _cookiePoll.Stop();
    }

    private async void OnLoadAsync(object? sender, EventArgs e)
    {
        try
        {
            var userDataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AppleMusicLyrics",
                "WebView2Auth"
            );
            Directory.CreateDirectory(userDataDir);
            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await _webView.EnsureCoreWebView2Async(env);
            _webView.CoreWebView2.NavigationCompleted += async (_, _) => await TryReadCookieAsync();
            _webView.CoreWebView2.Navigate("https://music.apple.com/");
            _cookiePoll.Start();
        }
        catch (Exception ex)
        {
            _hint.Text = $"初始化登录视图失败：{ex.Message}";
        }
    }

    private async Task TryReadCookieAsync()
    {
        if (_captured || IsDisposed || _webView.CoreWebView2 is null) return;
        try
        {
            var cookies = await _webView.CoreWebView2.CookieManager.GetCookiesAsync("https://music.apple.com");
            var mut = cookies.FirstOrDefault(c =>
                string.Equals(c.Name, "media-user-token", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(c.Value));

            if (mut is not null)
            {
                _captured = true;
                _cookiePoll.Stop();
                CapturedMediaUserToken = mut.Value;
                DialogResult = DialogResult.OK;
                Close();
            }
        }
        catch { }
    }
}
