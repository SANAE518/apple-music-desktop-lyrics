using System.Drawing;
using System.Drawing.Drawing2D;
using AppleMusicLyrics.Models;

namespace AppleMusicLyrics.UI;

public sealed class TrayIconManager : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _lockItem;
    private readonly ToolStripMenuItem _topMostItem;
    private readonly ToolStripMenuItem _autoStartItem;
    private readonly Dictionary<string, ToolStripMenuItem> _layoutItems = new();
    private readonly Dictionary<string, ToolStripMenuItem> _backdropItems = new();
    private readonly Dictionary<string, ToolStripMenuItem> _animItems = new();

    public event Action? ToggleClickThroughRequested;
    public event Action? ToggleTopMostRequested;
    public event Action? ToggleVisibilityRequested;
    public event Action<string>? LayoutModeRequested;
    public event Action<string>? BackdropStyleRequested;
    public event Action<string>? AnimationModeRequested;
    public event Action? OpenSettingsRequested;
    public event Action? OpenSearchRequested;
    public event Action? ToggleAutoStartRequested;
    public event Action? ExitRequested;

    public TrayIconManager()
    {
        var menu = new ContextMenuStrip();

        _lockItem = new ToolStripMenuItem("锁定鼠标穿透 (Ctrl+Alt+L)", null, (_, _) => ToggleClickThroughRequested?.Invoke());
        _topMostItem = new ToolStripMenuItem("窗口置顶", null, (_, _) => ToggleTopMostRequested?.Invoke());
        var toggleVisItem = new ToolStripMenuItem("显示 / 隐藏窗口 (Ctrl+Alt+H)", null, (_, _) => ToggleVisibilityRequested?.Invoke());

        // Layout submenu
        var layoutMenu = new ToolStripMenuItem("停靠布局模式");
        foreach (var (key, label) in new[]
        {
            ("dock-left", "左侧停靠 (Ctrl+Alt+←)"),
            ("dock-right", "右侧停靠 (Ctrl+Alt+→)"),
            ("floating", "自由浮动")
        })
        {
            var item = new ToolStripMenuItem(label, null, (_, _) => LayoutModeRequested?.Invoke(key));
            _layoutItems[key] = item;
            layoutMenu.DropDownItems.Add(item);
        }

        // Backdrop 5-state submenu
        var backdropMenu = new ToolStripMenuItem("背景材质样式 (Ctrl+Alt+B)");
        foreach (var (key, label) in new[]
        {
            ("normal", "正常 (Normal)"),
            ("clear", "透明 (Clear)"),
            ("opaque", "不透明 (Opaque)"),
            ("blur", "模糊 (Blur)"),
            ("acrylic", "亚克力 (Acrylic)")
        })
        {
            var item = new ToolStripMenuItem(label, null, (_, _) => BackdropStyleRequested?.Invoke(key));
            _backdropItems[key] = item;
            backdropMenu.DropDownItems.Add(item);
        }

        // Animation mode submenu (v1.1)
        var animMenu = new ToolStripMenuItem("歌词动效模式");
        foreach (var (key, label) in new[]
        {
            ("fluid", "Apple Music 流体动效（沉浸）"),
            ("smooth", "正常平稳切换（无跳动低负载）")
        })
        {
            var item = new ToolStripMenuItem(label, null, (_, _) => AnimationModeRequested?.Invoke(key));
            _animItems[key] = item;
            animMenu.DropDownItems.Add(item);
        }

        var settingsItem = new ToolStripMenuItem("打开设置面板…", null, (_, _) => OpenSettingsRequested?.Invoke());
        var searchItem = new ToolStripMenuItem("手动搜索 / 重匹配歌词…", null, (_, _) => OpenSearchRequested?.Invoke());
        _autoStartItem = new ToolStripMenuItem("开机自动启动", null, (_, _) => ToggleAutoStartRequested?.Invoke());
        var exitItem = new ToolStripMenuItem("退出程序", null, (_, _) => ExitRequested?.Invoke());

        menu.Items.Add(_lockItem);
        menu.Items.Add(_topMostItem);
        menu.Items.Add(toggleVisItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(layoutMenu);
        menu.Items.Add(backdropMenu);
        menu.Items.Add(animMenu);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(settingsItem);
        menu.Items.Add(searchItem);
        menu.Items.Add(_autoStartItem);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(exitItem);

        _notifyIcon = new NotifyIcon
        {
            Icon = CreateAppIcon(),
            Text = "Apple Music 桌面歌词",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenSettingsRequested?.Invoke();
    }

    public void SyncState(AppConfig cfg)
    {
        _lockItem.Checked = cfg.ClickThrough;
        _lockItem.Text = cfg.ClickThrough
            ? "解锁鼠标穿透 (Ctrl+Alt+L)"
            : "锁定鼠标穿透 (Ctrl+Alt+L)";
        _topMostItem.Checked = cfg.AlwaysOnTop;
        _autoStartItem.Checked = cfg.AutoStart;

        foreach (var (key, item) in _layoutItems)
            item.Checked = key == cfg.LayoutMode;
        foreach (var (key, item) in _backdropItems)
            item.Checked = key == cfg.BackdropStyle;
        foreach (var (key, item) in _animItems)
            item.Checked = key == cfg.AnimationMode;
    }

    public void ShowBalloon(string title, string message)
    {
        try
        {
            _notifyIcon.ShowBalloonTip(2000, title, message, ToolTipIcon.Info);
        }
        catch { }
    }

    private static Icon CreateAppIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        // Apple Music coral-pink gradient rounded badge
        using var path = new GraphicsPath();
        int r = 7;
        path.AddArc(1, 1, r * 2, r * 2, 180, 90);
        path.AddArc(30 - r * 2, 1, r * 2, r * 2, 270, 90);
        path.AddArc(30 - r * 2, 30 - r * 2, r * 2, r * 2, 0, 90);
        path.AddArc(1, 30 - r * 2, r * 2, r * 2, 90, 90);
        path.CloseFigure();

        using var brush = new LinearGradientBrush(
            new Point(0, 0),
            new Point(32, 32),
            Color.FromArgb(255, 250, 36, 60),
            Color.FromArgb(255, 251, 92, 116)
        );
        g.FillPath(brush, path);

        // Crisp white musical note glyph
        using var white = new SolidBrush(Color.White);
        using var pen = new Pen(Color.White, 2.4f);
        g.FillEllipse(white, 8, 20, 6.5f, 5.2f);
        g.FillEllipse(white, 18, 18, 6.5f, 5.2f);
        g.DrawLine(pen, 13.8f, 22, 13.8f, 9.5f);
        g.DrawLine(pen, 23.8f, 20, 23.8f, 7.5f);
        g.DrawLine(new Pen(Color.White, 3.0f), 13.2f, 9.5f, 24.4f, 7.5f);

        IntPtr hIcon = bmp.GetHicon();
        return Icon.FromHandle(hIcon);
    }

    public void Dispose()
    {
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
    }
}
