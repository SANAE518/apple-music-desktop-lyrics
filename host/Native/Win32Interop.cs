using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace AppleMusicLyrics.Native;

public static class Win32Interop
{
    public const int GWL_EXSTYLE = -20;
    public const int WS_EX_LAYERED = 0x00080000;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_NOACTIVATE = 0x08000000;
    public const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    public const int WM_NCHITTEST = 0x0084;
    public const int WM_NCLBUTTONDOWN = 0x00A1;
    public const int WM_ERASEBKGND = 0x0014;
    public const int WM_GETMINMAXINFO = 0x0024;
    public const int WM_SIZING = 0x0214;
    public const int WM_DPICHANGED = 0x02E0;
    public const int WM_DISPLAYCHANGE = 0x007E;
    public const int WM_SETTINGCHANGE = 0x001A;
    public const int WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;

    public const int WMSZ_LEFT = 1;
    public const int WMSZ_RIGHT = 2;
    public const int WMSZ_TOP = 3;
    public const int WMSZ_TOPLEFT = 4;
    public const int WMSZ_TOPRIGHT = 5;
    public const int WMSZ_BOTTOM = 6;
    public const int WMSZ_BOTTOMLEFT = 7;
    public const int WMSZ_BOTTOMRIGHT = 8;

    public const uint ABM_GETSTATE = 0x00000004;
    public const uint ABS_AUTOHIDE = 0x00000001;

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
    public const uint SWP_SHOWWINDOW = 0x0040;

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
    public struct RECT : IEquatable<RECT>
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;

        public bool Equals(RECT other)
            => Left == other.Left && Top == other.Top && Right == other.Right && Bottom == other.Bottom;

        public override bool Equals(object? obj) => obj is RECT other && Equals(other);
        public override int GetHashCode() => HashCode.Combine(Left, Top, Right, Bottom);
        public static bool operator ==(RECT a, RECT b) => a.Equals(b);
        public static bool operator !=(RECT a, RECT b) => !a.Equals(b);
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    public readonly record struct MonitorDockMetrics(
        RECT RcMonitor,
        RECT RcWork,
        RECT EffectiveDockRect,
        bool IsTaskbarAutoHide,
        string DeviceName
    );

    private readonly record struct DwmAppliedState(
        bool FrameInitialized,
        AccentState State,
        uint Flags,
        uint Abgr
    );

    private static readonly ConcurrentDictionary<IntPtr, DwmAppliedState> DwmCache = new();

    public delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref RECT lprcMonitor, IntPtr dwData);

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
        ACCENT_ENABLE_HOSTBACKDROP = 5,
        ACCENT_INVALID_STATE = 6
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
    public static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("shell32.dll")]
    public static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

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

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref PROCESS_POWER_THROTTLING_STATE processInformation,
        int processInformationSize);

    /// <summary>
    /// v1.6.1 (Fix #8): Disables Windows 11 EcoQoS process power throttling when 120Hz mode is active
    /// so the unfocused / click-through lyrics overlay never gets pushed onto throttled 60Hz cadence.
    /// </summary>
    public static void SetHighRefreshPowerPolicy(bool enable120Hz)
    {
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
                ControlMask = enable120Hz ? PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u,
                StateMask = 0u
            };
            SetProcessInformation(
                GetCurrentProcess(),
                ProcessPowerThrottling,
                ref state,
                Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch { }
    }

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
    /// v1.6 (P0 #4): Reads live Windows system accent color purely from Win32 DWM Registry
    /// without allocating any transient WinRT UISettings RCW objects (zero GC finalizer churn!).
    /// </summary>
    public static string GetWindowsAccentColorHex()
    {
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
            if (key?.GetValue("ColorizationColor") is int argb)
            {
                byte r = (byte)((argb >> 16) & 0xFF);
                byte g = (byte)((argb >> 8) & 0xFF);
                byte b = (byte)(argb & 0xFF);
                return $"#{r:X2}{g:X2}{b:X2}";
            }
        }
        catch { }

        return "#0078D4";
    }

    /// <summary>
    /// Independent Settings / Auxiliary Window frameless rounded frame:
    ///   - Enables Windows 11 native rounded corners (DWMWCP_ROUND) exclusively for settings/dialog windows.
    ///   - Applies immersive dark mode and clears the default bright DWM outline.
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
    /// v1.6.1 (Fix #1): Folds the user picker's brightness (HSV Value) and alpha into a target RGB hex
    /// (such as Windows System Accent color) so vivid neon system accents never wash out blur/acrylic
    /// into a blinding bright-blue veil.
    /// </summary>
    public static string ApplyBrightnessAndAlpha(string accentHex, string referenceArgbHex, bool forceOpaque = false)
    {
        var (refA, refR, refG, refB) = ParseArgbHex(referenceArgbHex);
        var (_, accR, accG, accB) = ParseArgbHex(accentHex);

        double refV = Math.Max(refR, Math.Max(refG, refB)) / 255.0;
        double accMax = Math.Max(accR, Math.Max(accG, accB)) / 255.0;
        double scale = accMax > 0.001 ? Math.Clamp(refV / accMax, 0.04, 1.0) : 0.15;

        byte outR = (byte)Math.Clamp((int)Math.Round(accR * scale), 0, 255);
        byte outG = (byte)Math.Clamp((int)Math.Round(accG * scale), 0, 255);
        byte outB = (byte)Math.Clamp((int)Math.Round(accB * scale), 0, 255);
        byte outA = forceOpaque ? (byte)0xFF : refA;
        return $"#{outA:X2}{outR:X2}{outG:X2}{outB:X2}";
    }

    public static void ClearBackdropCache(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
            DwmCache.TryRemove(hwnd, out _);
    }

    /// <summary>
    /// Initializes DWM frame attributes ONCE for a Windows.UI.Composition HostBackdrop window:
    ///   - Strictly enforces 90° square corners (DWMWCP_DONOTROUND) & zero DWM border.
    ///   - Activates ACCENT_ENABLE_HOSTBACKDROP (5) + DwmExtendFrameIntoClientArea(-1) so
    ///     Compositor.CreateHostBackdropBrush() samples live desktop pixels behind the window
    ///     while never needing runtime DWM mode tearing/flushing on slider drags or mode switches.
    /// </summary>
    public static void InitializeCompositionHostFrame(IntPtr hwnd)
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

            int backdropNone = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropNone, sizeof(int));

            SetAccentPolicy(hwnd, new AccentPolicy
            {
                AccentState = AccentState.ACCENT_ENABLE_HOSTBACKDROP,
                AccentFlags = 0,
                GradientColor = 0,
                AnimationId = 0
            });

            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);

            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }
        catch { }
    }

    /// <summary>
    /// v1.6.1 Backdrop Engine (Fix #1 + P0 #1 + P0 #2):
    ///   - Strictly enforces 90° square corners (DWMWCP_DONOTROUND) & zero DWM border across all 5 states.
    ///   - Fix #1 (Normal / Clear / Blur 0% transparency chain): ALWAYS re-asserts
    ///     DwmExtendFrameIntoClientArea(hwnd, {-1,-1,-1,-1}) AFTER DWMSBT_NONE & ACCENT_DISABLED so
    ///     Windows 11 DWM never drops per-pixel alpha transparency back to opaque solid black (#000000)!
    ///   - Fix #1 (Blur >0% color fidelity): Strictly uses the brightness/opacity-folded tint color with
    ///     bounded translucent alpha (never inflates alpha by +135 into a milky bright-blue wall).
    ///   - P0 #2: Caches last DWM state per HWND to skip redundant Win32 calls during smooth slider drag.
    /// </summary>
    public static void ApplyBackdrop(
        IntPtr hwnd,
        string style,
        string argbHex,
        int blurStrengthPercent = 50,
        bool forceReapply = false)
    {
        if (hwnd == IntPtr.Zero) return;

        try
        {
            var (a, r, g, b) = ParseArgbHex(argbHex);
            bool isWin11 = Environment.OSVersion.Version.Build >= 22000;
            int strength = Math.Clamp(blurStrengthPercent, 0, 100);

            AccentState targetState = AccentState.ACCENT_DISABLED;
            uint targetFlags = 0;
            uint targetAbgr = 0;

            if (style == "blur")
            {
                if (strength <= 0)
                {
                    // 0% clear mode: completely unload DWM blur (ACCENT_DISABLED + DWMSBT_NONE),
                    // keeping extended glass frame active so transparent WebView2 + CSS rgba cleanly shows wallpaper!
                    targetState = AccentState.ACCENT_DISABLED;
                    targetFlags = 0;
                    targetAbgr = 0;
                }
                else if (isWin11)
                {
                    // Keep alpha proportional to the user's chosen opacity (never blow up 16% into 65% opaque fog!)
                    double s = strength / 100.0;
                    double scaled = Math.Max(1.0, a) * (0.20 + 0.95 * s);
                    int cap = Math.Clamp((int)Math.Round(a * 1.25) + 18, 24, 155);
                    byte blurAlpha = (byte)Math.Clamp((int)Math.Round(scaled), 1, cap);
                    targetState = AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND;
                    targetFlags = 0;
                    targetAbgr = ToAbgr(blurAlpha, r, g, b);
                }
                else
                {
                    double s = strength / 100.0;
                    byte blurAlpha = (byte)Math.Clamp((int)Math.Round(Math.Max(1.0, (double)a) * (0.20 + s * 0.95)), 1, 155);
                    targetState = AccentState.ACCENT_ENABLE_BLURBEHIND;
                    targetFlags = 0;
                    targetAbgr = ToAbgr(blurAlpha, r, g, b);
                }
            }
            else if (style == "acrylic")
            {
                byte acrylicAlpha = Math.Max((byte)14, a);
                targetState = AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND;
                targetFlags = 2;
                targetAbgr = ToAbgr(acrylicAlpha, r, g, b);
            }

            bool hasPrev = DwmCache.TryGetValue(hwnd, out var prev);
            if (!forceReapply
                && hasPrev
                && prev.FrameInitialized
                && prev.State == targetState
                && prev.Flags == targetFlags
                && prev.Abgr == targetAbgr)
            {
                return;
            }

            bool needFrameInit = forceReapply || !hasPrev || !prev.FrameInitialized;
            bool stateTransition = needFrameInit || prev.State != targetState || prev.Flags != targetFlags;

            if (needFrameInit)
            {
                int noRound = DWMWCP_DONOTROUND;
                DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref noRound, sizeof(int));

                uint noBorder = DWMWA_COLOR_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref noBorder, sizeof(uint));

                int dark = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            }

            if (stateTransition)
            {
                // Always reset Win11 system backdrop attribute to DWMSBT_NONE before updating accent
                int backdropNone = DWMSBT_NONE;
                DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref backdropNone, sizeof(int));
            }

            // Emit intermediate ACCENT_DISABLED only when switching between two DIFFERENT active accent modes
            if (hasPrev
                && prev.State != AccentState.ACCENT_DISABLED
                && targetState != AccentState.ACCENT_DISABLED
                && (prev.State != targetState || prev.Flags != targetFlags))
            {
                SetAccentPolicy(hwnd, new AccentPolicy
                {
                    AccentState = AccentState.ACCENT_DISABLED,
                    AccentFlags = 0,
                    GradientColor = 0,
                    AnimationId = 0
                });
            }

            SetAccentPolicy(hwnd, new AccentPolicy
            {
                AccentState = targetState,
                AccentFlags = targetFlags,
                GradientColor = targetAbgr,
                AnimationId = 0
            });

            // CRITICAL (v1.6.1 Fix #1): Always re-assert DwmExtendFrameIntoClientArea(-1) AFTER
            // DWMSBT_NONE & SetAccentPolicy on every state transition so Windows 11 DWM keeps
            // per-pixel alpha composition alive for Normal, Clear, and Blur 0% modes!
            if (stateTransition || targetState == AccentState.ACCENT_DISABLED)
            {
                var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                DwmExtendFrameIntoClientArea(hwnd, ref margins);
            }

            DwmCache[hwnd] = new DwmAppliedState(true, targetState, targetFlags, targetAbgr);

            if (stateTransition)
            {
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                    SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
                RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RDW_INVALIDATE | RDW_ERASE | RDW_FRAME | RDW_ALLCHILDREN);
                DwmFlush();
            }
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

    /// <summary>
    /// v1.6 (P0 #7): Ensures child/auxiliary windows (Settings, Login, Crash dialog) always sit
    /// strictly ABOVE the main lyrics window in TopMost Z-order, and drop back to normal Z-order
    /// when AlwaysOnTop is disabled.
    /// </summary>
    public static void EnforceWindowAbove(IntPtr topHwnd, IntPtr belowHwnd, bool topMost, bool activate = false)
    {
        if (topHwnd == IntPtr.Zero) return;
        try
        {
            if (topMost)
            {
                uint topFlags = SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW | (activate ? 0 : SWP_NOACTIVATE);
                SetWindowPos(topHwnd, HWND_TOPMOST, 0, 0, 0, 0, topFlags);
                if (belowHwnd != IntPtr.Zero && belowHwnd != topHwnd)
                {
                    // Place main lyrics window directly behind the top auxiliary window inside the topmost band
                    SetWindowPos(belowHwnd, topHwnd, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
                }
            }
            else
            {
                SetWindowPos(topHwnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        }
        catch { }
    }

    /// <summary>
    /// v1.6 (P0 #5): Dual-source taskbar auto-hide check via SHAppBarMessage(ABM_GETSTATE).
    /// </summary>
    public static bool IsTaskbarAutoHide()
    {
        try
        {
            var abd = new APPBARDATA { cbSize = Marshal.SizeOf<APPBARDATA>() };
            IntPtr state = SHAppBarMessage(ABM_GETSTATE, ref abd);
            return ((uint)state.ToInt64() & ABS_AUTOHIDE) != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// v1.6 (P0 #5): Unified physical-pixel monitor & taskbar dock metrics combining
    /// SHAppBarMessage(ABM_GETSTATE) with GetMonitorInfoW(rcWork / rcMonitor).
    /// </summary>
    public static MonitorDockMetrics GetMonitorDockMetrics(IntPtr hwnd, string? preferredDeviceName = null)
    {
        bool autoHide = IsTaskbarAutoHide();
        MONITORINFOEX chosen = default;
        bool found = false;

        if (!string.IsNullOrWhiteSpace(preferredDeviceName))
        {
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
            {
                var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMon, ref mi)
                    && string.Equals(mi.szDevice, preferredDeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = mi;
                    found = true;
                    return false;
                }
                return true;
            }, IntPtr.Zero);
        }

        if (!found)
        {
            IntPtr hMon = hwnd != IntPtr.Zero
                ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)
                : MonitorFromWindow(IntPtr.Zero, 1); // MONITOR_DEFAULTTOPRIMARY
            var mi = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                chosen = mi;
                found = true;
            }
        }

        if (!found)
        {
            var scr = System.Windows.Forms.Screen.PrimaryScreen ?? System.Windows.Forms.Screen.AllScreens[0];
            var monRect = new RECT { Left = scr.Bounds.Left, Top = scr.Bounds.Top, Right = scr.Bounds.Right, Bottom = scr.Bounds.Bottom };
            var workRect = new RECT { Left = scr.WorkingArea.Left, Top = scr.WorkingArea.Top, Right = scr.WorkingArea.Right, Bottom = scr.WorkingArea.Bottom };
            bool workSmaller = workRect.Height < monRect.Height || workRect.Width < monRect.Width;
            RECT eff = (!autoHide && workSmaller) ? workRect : monRect;
            return new MonitorDockMetrics(monRect, workRect, eff, autoHide, scr.DeviceName);
        }

        bool hasVisibleTaskbar = !autoHide && (chosen.rcWork.Height < chosen.rcMonitor.Height || chosen.rcWork.Width < chosen.rcMonitor.Width);
        RECT effectiveDock = hasVisibleTaskbar ? chosen.rcWork : chosen.rcMonitor;
        return new MonitorDockMetrics(chosen.rcMonitor, chosen.rcWork, effectiveDock, autoHide, chosen.szDevice ?? string.Empty);
    }

    public static void SetWindowBoundsPhysical(IntPtr hwnd, int x, int y, int width, int height)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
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
