using System.Drawing;
using System.Reflection;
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
    private readonly Dictionary<int, ToolStripMenuItem> _blurStrengthItems = new();
    private readonly Dictionary<string, ToolStripMenuItem> _animItems = new();
    private Icon? _loadedIcon;
    private bool _disposed;

    public event Action? ToggleClickThroughRequested;
    public event Action? ToggleTopMostRequested;
    public event Action? ToggleVisibilityRequested;
    public event Action<string>? LayoutModeRequested;
    public event Action<string>? BackdropStyleRequested;
    public event Action<int>? BlurStrengthRequested;
    public event Action<string>? AnimationModeRequested;
    public event Action? OpenSettingsRequested;
    public event Action? OpenSearchRequested;
    public event Action? ToggleAutoStartRequested;
    public event Action? ExitRequested;

    public TrayIconManager()
    {
        var menu = new ContextMenuStrip();

        _lockItem = new ToolStripMenuItem("锁定鼠标穿透", null, (_, _) => ToggleClickThroughRequested?.Invoke());
        _topMostItem = new ToolStripMenuItem("窗口置顶", null, (_, _) => ToggleTopMostRequested?.Invoke());
        var toggleVisItem = new ToolStripMenuItem("显示 / 隐藏歌词窗口", null, (_, _) => ToggleVisibilityRequested?.Invoke());

        var layoutMenu = new ToolStripMenuItem("停靠布局模式");
        foreach (var (key, label) in new[]
        {
            ("dock-left", "左侧停靠"),
            ("dock-right", "右侧停靠"),
            ("floating", "自由浮动")
        })
        {
            var item = new ToolStripMenuItem(label, null, (_, _) => LayoutModeRequested?.Invoke(key));
            _layoutItems[key] = item;
            layoutMenu.DropDownItems.Add(item);
        }

        var backdropMenu = new ToolStripMenuItem("背景材质样式");
        foreach (var (key, label) in new[]
        {
            ("normal", "正常"),
            ("clear", "透明"),
            ("opaque", "不透明"),
            ("blur", "模糊"),
            ("acrylic", "亚克力")
        })
        {
            var item = new ToolStripMenuItem(label, null, (_, _) => BackdropStyleRequested?.Invoke(key));
            _backdropItems[key] = item;
            backdropMenu.DropDownItems.Add(item);
        }

        var blurStrengthMenu = new ToolStripMenuItem("模糊程度");
        foreach (var (val, label) in new[]
        {
            (0, "清透（无模糊）"),
            (25, "轻微模糊"),
            (50, "标准毛玻璃"),
            (75, "深厚磨砂"),
            (100, "强雾化")
        })
        {
            var item = new ToolStripMenuItem(label, null, (_, _) => BlurStrengthRequested?.Invoke(val));
            _blurStrengthItems[val] = item;
            blurStrengthMenu.DropDownItems.Add(item);
        }
        backdropMenu.DropDownItems.Add(new ToolStripSeparator());
        backdropMenu.DropDownItems.Add(blurStrengthMenu);

        var animMenu = new ToolStripMenuItem("歌词动效模式");
        foreach (var (key, label) in new[]
        {
            ("fluid", "Apple Music 流体动效"),
            ("smooth", "正常平稳切换（低负载）")
        })
        {
            var item = new ToolStripMenuItem(label, null, (_, _) => AnimationModeRequested?.Invoke(key));
            _animItems[key] = item;
            animMenu.DropDownItems.Add(item);
        }

        var settingsItem = new ToolStripMenuItem("打开设置窗口…", null, (_, _) => OpenSettingsRequested?.Invoke());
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

        // v1.2 (Section 4.2.1): Load dedicated low-resolution centered "L" icon for system tray!
        _loadedIcon = LoadEmbeddedIcon("tray.ico") ?? LoadEmbeddedIcon("app.ico") ?? SystemIcons.Application;

        _notifyIcon = new NotifyIcon
        {
            Icon = _loadedIcon,
            Text = "Apple Music 桌面歌词",
            ContextMenuStrip = menu,
            Visible = true
        };

        _notifyIcon.DoubleClick += (_, _) => OpenSettingsRequested?.Invoke();
    }

    public static Icon? LoadEmbeddedIcon(string fileName)
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith(fileName, StringComparison.OrdinalIgnoreCase));
            if (resName is null) return null;
            using var stream = asm.GetManifestResourceStream(resName);
            if (stream is null) return null;
            return new Icon(stream);
        }
        catch
        {
            return null;
        }
    }

    public void SyncState(AppConfig cfg)
    {
        if (_disposed) return;
        try
        {
            _lockItem.Checked = cfg.ClickThrough;
            _lockItem.Text = cfg.ClickThrough
                ? "解锁鼠标穿透"
                : "锁定鼠标穿透";
            _topMostItem.Checked = cfg.AlwaysOnTop;
            _autoStartItem.Checked = cfg.AutoStart;

            foreach (var (key, item) in _layoutItems)
                item.Checked = key == cfg.LayoutMode;
            foreach (var (key, item) in _backdropItems)
                item.Checked = key == cfg.BackdropStyle;
            int strength = Math.Clamp(cfg.BlurStrength, 0, 100);
            foreach (var (val, item) in _blurStrengthItems)
                item.Checked = cfg.BackdropStyle == "blur" && strength == val;
            foreach (var (key, item) in _animItems)
                item.Checked = key == cfg.AnimationMode;
        }
        catch { }
    }

    public void ShowBalloon(string title, string message)
    {
        if (_disposed) return;
        try
        {
            _notifyIcon.ShowBalloonTip(2000, title, message, ToolTipIcon.Info);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
        }
        catch { }
        try
        {
            if (_loadedIcon is not null && !ReferenceEquals(_loadedIcon, SystemIcons.Application))
                _loadedIcon.Dispose();
        }
        catch { }
    }
}
