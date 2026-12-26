using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Windows.UI.ViewManagement;

namespace AppleMusicLyrics.Native;

public static class Win32Interop
{
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const int WM_NCHITTEST = 0x0084;
    public const int WM_NCLBUTTONDOWN = 0x00A1;
    public const int WM_ERASEBKGND = 0x0014;
    public const int WM_DPICHANGED = 0x02E0;
    public const int WM_DISPLAYCHANGE = 0x007E;
    public const int WM_SETTINGCHANGE = 0x001A;
    public const int WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;

    public const int HTCAPTION = 2;
    public const int HTLEFT = 10;
    public const int HTRIGHT = 11;
    public const int HTTOP = 12;
    public const int HTTOPLEFT = 13;
    public const int HTTOPRIGHT = 14;
    public const int HTBOTTOM = 15;
    public const int HTBOTTOMLEFT = 16;
    public const int HTBOTTOMRIGHT = 17;

    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOMOVE = 0x0002;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_FRAMECHANGED = 0x0020;

    public const uint RDW_INVALIDATE = 0x0001;
    public const uint RDW_ERASE = 0x0004;
    public const uint RDW_ALLCHILDREN = 0x0080;
    public const uint RDW_UPDATENOW = 0x0100;
    public const uint RDW_FRAME = 0x0400;

    public const int SW_RESTORE = 9;
    public const int SW_SHOW = 5;

    public static readonly IntPtr HWND_TOPMOST = new(-1);
    public static readonly IntPtr HWND_NOTOPMOST = new(-2);

    // DWM attributes
    public const int DWMWA_NCRENDERING_POLICY = 2;
    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWA_BORDER_COLOR = 34;
    public const int DWMWA_SYSTEMBACKDROP_TYPE = 38;

    public const int DWMWCP_DONOTROUND = 1;
    public const int DWMWCP_ROUND = 2;
    public const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;

    public const int DWMSBT_NONE = 1;
    public const int DWMSBT_MAINWINDOW = 2;
    public const int DWMSBT_TRANSIENTWINDOW = 3;

    public const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct MARGINS
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    public enum AccentState
    {
        ACCENT_DISABLED = 0,
        ACCENT_ENABLE_GRADIENT = 1,
        ACCENT_ENABLE_TRANSPARENTGRADIENT = 2,
        ACCENT_ENABLE_BLURBEHIND = 3,
        ACCENT_ENABLE_ACRYLICBLURBEHIND = 4,
        ACCENT_INVALID_STATE = 5
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct AccentPolicy
    {
        public AccentState AccentState;
        public uint AccentFlags;
        public uint GradientColor; // 0xAABBGGRR
        public uint AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    public const int WCA_ACCENT_POLICY = 19;

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("dwmapi.dll")]
    public static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref uint attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    [DllImport("gdi32.dll")]
    public static extern bool PatBlt(IntPtr hdc, int x, int y, int w, int h, uint rop);

    public const uint BLACKNESS = 0x00000042;

    public static (byte A, byte R, byte G, byte B) ParseArgbHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return (0xCC, 0x18, 0x18, 0x1C);
        var s = hex.Trim().TrimStart('#');
        try
        {
            if (s.Length == 8)
            {
                return (
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16),
                    Convert.ToByte(s[6..8], 16)
                );
            }
            if (s.Length == 6)
            {
                return (
                    0xFF,
                    Convert.ToByte(s[0..2], 16),
                    Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16)
                );
            }
        }
        catch { }
        return (0xCC, 0x18, 0x18, 0x1C);
    }

    public static uint ToAbgr(byte a, byte r, byte g, byte b)
        => ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;

    private static void SetAccentPolicy(IntPtr hwnd, AccentPolicy accent)
    {
        int size = Marshal.SizeOf(accent);
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData
            {
                Attribute = WCA_ACCENT_POLICY,
                Data = ptr,
                SizeOfData = size
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    /// <summary>
    /// Reads the live Windows system accent color as "#RRGGBB" via WinRT UISettings (with DWM registry fallback).
    /// </summary>
    public static string GetWindowsAccentColorHex()
    {
        try
        {
            var ui = new UISettings();
            var c = ui.GetColorValue(UIColorType.Accent);
            return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
        }
        catch { }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
            if (key?.GetValue("AccentColor") is int abgr)
            {
                byte r = (byte)(abgr & 0xFF);
                byte g = (byte)((abgr >> 8) & 0xFF);
                byte b = (byte)((abgr >> 16) & 0xFF);
                return $"#{r:X2}{g:X2}{b:X2}";
            }
        }
        catch { }

        return "#0078D4";
    }

    /// <summary>
    /// v1.3 Independent Settings Window frameless rounded frame:
    ///   - Enables Windows 11 native rounded corners (DWMWCP_ROUND) exclusively for the standalone settings window.
    ///   - Applies immersive dark mode and clears the default bright DWM outline so the CSS 1px inner stroke stays crisp.
    ///   - NEVER used by the main lyrics overlay, which strictly enforces DWMWCP_DONOTROUND in ApplyBackdrop.
    /// </summary>
    public static void ApplySettingsWindowFrame(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            int round = DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));

            uint noBorder = DWMWA_COLOR_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noBorder, sizeof(uint));
        }
        catch { }
    }

    /// <summary>
    /// v1.2 Backdrop Engine:
    ///   - Strictly enforces 90° square corners (DWMWCP_DONOTROUND) & zero DWM border across all 5 states.
    ///   - Fixes Windows 11 22H2+ "Blur" solid-black bug by clearing conflicting flags and using supported
    ///     low-alpha ACCENT_ENABLE_ACRYLICBLURBEHIND (clean transparent Gaussian blur revealing desktop wallpaper)
    ///     instead of deprecated ACCENT_ENABLE_BLURBEHIND which black-screens under Win11 DWM + WebView2.
    ///   - Explicitly flushes DWM material to ACCENT_DISABLED in Clear / Normal / Opaque modes.
    /// </summary>
    public static void ApplyBackdrop(IntPtr hwnd, string style, string argbHex, int blurStrengthPercent = 50)
    {
        if (hwnd == IntPtr.Zero) return;

        try
        {
            int noRound = DWMWCP_DONOTROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(int));

            uint noBorder = DWMWA_COLOR_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noBorder, sizeof(uint));

            int dark = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

            // Clear any conflicting Win11 system backdrop flag first
            int backdropNone = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropNone, sizeof(int));

            // Clear previous accent state cleanly before transitioning
            SetAccentPolicy(hwnd, new AccentPolicy
            {
                AccentState = AccentState.ACCENT_DISABLED,
                AccentFlags = 0,
                GradientColor = 0,
                AnimationId = 0
            });

            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            var (a, r, g, b) = ParseArgbHex(argbHex);
            bool isWin11 = Environment.OSVersion.Version.Build >= 22000;
            int strength = Math.Clamp(blurStrengthPercent, 0, 100);

            if (style == "blur")
            {
                if (strength <= 4)
                {
                    // 0% strength: clear wallpaper transparency with zero Gaussian blur
                    byte clearAlpha = (byte)Math.Clamp((int)Math.Round(a * 0.08), 1, 24);
                    SetAccentPolicy(hwnd, new AccentPolicy
                    {
                        AccentState = AccentState.ACCENT_ENABLE_TRANSPARENTGRADIENT,
                        AccentFlags = 0,
                        GradientColor = ToAbgr(clearAlpha, r, g, b),
                        AnimationId = 0
                    });
                }
                else if (isWin11)
                {
                    // On Win11 22H2+, legacy ACCENT_ENABLE_BLURBEHIND renders opaque black with WebView2!
                    // Using ACCENT_ENABLE_ACRYLICBLURBEHIND with AccentFlags=0 yields real-time wallpaper
                    // Gaussian blur. BlurStrength anchors 50% to the classic airy blur and smoothly deepens
                    // the frosted veil up to 100% (+135 alpha), or thins it toward clear glass near 0%.
                    double baseAlpha = Math.Max(2.0, a * 0.55);
                    double strengthFactor = strength <= 50
                        ? 0.08 + (strength / 50.0) * 0.92
                        : 1.0 + ((strength - 50) / 50.0) * (135.0 / baseAlpha);
                    byte blurAlpha = (byte)Math.Clamp((int)Math.Round(baseAlpha * strengthFactor), 1, 235);
                    SetAccentPolicy(hwnd, new AccentPolicy
                    {
                        AccentState = AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND,
                        AccentFlags = 0,
                        GradientColor = ToAbgr(blurAlpha, r, g, b),
                        AnimationId = 0
                    });
                }
                else
                {
                    double s = strength / 100.0;
                    byte blurAlpha = (byte)Math.Clamp((int)Math.Round(Math.Max(1.0, (double)a) * (0.25 + s * 0.9)), 1, 235);
                    SetAccentPolicy(hwnd, new AccentPolicy
                    {
                        AccentState = AccentState.ACCENT_ENABLE_BLURBEHIND,
                        AccentFlags = 0,
                        GradientColor = ToAbgr(blurAlpha, r, g, b),
                        AnimationId = 0
                    });
                }
            }
            else if (style == "acrylic")
            {
                // Richer frosted acrylic tint (distinct from lightweight transparent Blur)
                byte acrylicAlpha = Math.Max((byte)18, a);
                SetAccentPolicy(hwnd, new AccentPolicy
                {
                    AccentState = AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND,
                    AccentFlags = 2,
                    GradientColor = ToAbgr(acrylicAlpha, r, g, b),
                    AnimationId = 0
                });
            }

            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN);
            DwmFlush();
        }
        catch { }
    }

    /// <summary>
    /// v1.2 (Section 2.1): Brings running Windows Apple Music window to the foreground,
    /// or launches Apple Music via shell:AppsFolder if not running.
    /// </summary>
    public static void ActivateOrLaunchAppleMusic()
    {
        try
        {
            IntPtr foundHwnd = FindAppleMusicWindow();
            if (foundHwnd != IntPtr.Zero)
            {
                if (IsIconic(foundHwnd))
                    ShowWindow(foundHwnd, SW_RESTORE);
                else
                    ShowWindow(foundHwnd, SW_SHOW);

                IntPtr fg = GetForegroundWindow();
                uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
                uint curThread = GetCurrentThreadId();
                uint targetThread = GetWindowThreadProcessId(foundHwnd, out _);

                bool attachedFg = false;
                bool attachedTarget = false;
                try
                {
                    if (fgThread != 0 && fgThread != curThread)
                        attachedFg = AttachThreadInput(curThread, fgThread, true);
                    if (targetThread != 0 && targetThread != curThread)
                        attachedTarget = AttachThreadInput(curThread, targetThread, true);

                    BringWindowToTop(foundHwnd);
                    SetForegroundWindow(foundHwnd);
                }
                finally
                {
                    if (attachedTarget) AttachThreadInput(curThread, targetThread, false);
                    if (attachedFg) AttachThreadInput(curThread, fgThread, false);
                }
                return;
            }

            // Not running -> launch installed Apple Music UWP / WinUI3 app
            string appUserModelId = ResolveAppleMusicAumid();
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"shell:AppsFolder\\{appUserModelId}",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static IntPtr FindAppleMusicWindow()
    {
        var applePids = new HashSet<uint>();
        try
        {
            foreach (var p in Process.GetProcessesByName("AppleMusic"))
            {
                applePids.Add((uint)p.Id);
                p.Dispose();
            }
        }
        catch { }

        IntPtr matchByPid = IntPtr.Zero;
        IntPtr matchByTitle = IntPtr.Zero;

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;

            var sbTitle = new StringBuilder(256);
            GetWindowText(hWnd, sbTitle, sbTitle.Capacity);
            string title = sbTitle.ToString().Trim();
            if (string.IsNullOrEmpty(title)) return true;
            // Never match our own desktop lyrics overlay
            if (title.Contains("桌面歌词", StringComparison.OrdinalIgnoreCase)) return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (applePids.Contains(pid))
            {
                matchByPid = hWnd;
                return false;
            }

            // UWP / WinUI apps sometimes host under ApplicationFrameHost with window title "Apple Music"
            if (string.Equals(title, "Apple Music", StringComparison.OrdinalIgnoreCase))
            {
                var sbCls = new StringBuilder(128);
                GetClassName(hWnd, sbCls, sbCls.Capacity);
                string cls = sbCls.ToString();
                if (cls.Contains("WinUIDesktopWin32WindowClass", StringComparison.OrdinalIgnoreCase)
                    || cls.Contains("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
                {
                    matchByTitle = hWnd;
                }
            }
            return true;
        }, IntPtr.Zero);

        return matchByPid != IntPtr.Zero ? matchByPid : matchByTitle;
    }

    private static string ResolveAppleMusicAumid()
    {
        try
        {
            var packagesDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Packages"
            );
            if (Directory.Exists(packagesDir))
            {
                var pkg = Directory.EnumerateDirectories(packagesDir, "AppleInc.AppleMusicWin*").FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(pkg))
                {
                    return $"{Path.GetFileName(pkg)}!App";
                }
            }
        }
        catch { }
        return "AppleInc.AppleMusicWin_nzyj5cx40ttqa!App";
    }

    public static void SetClickThrough(IntPtr hwnd, bool enable)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            long exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            if (enable)
            {
                exStyle |= WS_EX_LAYERED | WS_EX_TRANSPARENT;
            }
            else
            {
                exStyle &= ~WS_EX_TRANSPARENT;
                exStyle &= ~WS_EX_LAYERED;
            }
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(exStyle));
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        catch { }
    }

    public static void SetTopMost(IntPtr hwnd, bool topMost)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            SetWindowPos(hwnd, topMost ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }
        catch { }
    }

    public static MONITORINFOEX GetCurrentMonitorInfo(IntPtr hwnd)
    {
        IntPtr mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        GetMonitorInfo(mon, ref info);
        return info;
    }
}
