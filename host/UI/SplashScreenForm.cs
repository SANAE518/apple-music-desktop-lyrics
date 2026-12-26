using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Reflection;
using AppleMusicLyrics.Native;

namespace AppleMusicLyrics.UI;

/// <summary>
/// v1.3 Centered 3-Second Splash Screen (Section 2.1.1, Fig 8):
///   - Microsoft Phone Link style dark card (~480x280 DIP, #202020 background).
///   - High-res crisp "L词" icon centered, app title + lightweight status & subtle shimmer bar at bottom.
///   - Subtle rounded corners allowed ONLY on splash card (main lyrics window strictly stays sharp 90° square).
///   - Borderless, centered, TopMost, skip taskbar, smooth fade-in and fade-out.
/// </summary>
public sealed class SplashScreenForm : Form
{
    private readonly Bitmap? _iconBitmap;
    private readonly System.Windows.Forms.Timer _animTimer;
    private readonly System.Diagnostics.Stopwatch _watch = System.Diagnostics.Stopwatch.StartNew();
    private string _statusText = "正在初始化组件与媒体监听…";
    private bool _fadingOut;

    public SplashScreenForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = false;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(0x20, 0x20, 0x20);
        Opacity = 0.0;
        Text = "Apple Music 桌面歌词";

        // DPI-scaled 480x280 card
        float scale = DeviceDpi / 96f;
        if (scale < 0.75f || scale > 4f) scale = 1f;
        ClientSize = new Size((int)Math.Round(480 * scale), (int)Math.Round(280 * scale));

        _iconBitmap = LoadHighResAppIconBitmap();

        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += (_, _) =>
        {
            if (IsDisposed) return;
            if (!_fadingOut && Opacity < 1.0)
            {
                Opacity = Math.Min(1.0, Opacity + 0.12);
            }
            Invalidate();
        };
        _animTimer.Start();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= Win32Interop.WS_EX_TOOLWINDOW | Win32Interop.WS_EX_TOPMOST;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        try
        {
            int dark = 1;
            Win32Interop.DwmSetWindowAttribute(Handle, Win32Interop.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
            // Subtle rounded card allowed exclusively on the Splash Screen (Section 2.1.1)
            int round = Win32Interop.DWMWCP_ROUND;
            Win32Interop.DwmSetWindowAttribute(Handle, Win32Interop.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
            uint border = 0x00343438; // subtle dark grey hairline border (0x00BBGGRR)
            Win32Interop.DwmSetWindowAttribute(Handle, Win32Interop.DWMWA_BORDER_COLOR, ref border, sizeof(uint));
        }
        catch { }
    }

    public void SetStatus(string status)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => SetStatus(status)); } catch { }
            return;
        }
        _statusText = status;
        Invalidate();
    }

    public async Task FadeOutAndCloseAsync()
    {
        if (IsDisposed) return;
        _fadingOut = true;
        try
        {
            for (int i = 0; i < 12; i++)
            {
                if (IsDisposed) return;
                Opacity = Math.Max(0.0, 1.0 - (i + 1) / 12.0);
                await Task.Delay(18);
            }
        }
        catch { }
        finally
        {
            try { _animTimer.Stop(); } catch { }
            try { if (!IsDisposed) Close(); } catch { }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.HighQuality;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        int w = ClientSize.Width;
        int h = ClientSize.Height;
        float scale = w / 480f;

        // Clean Microsoft-style deep charcoal card backdrop (#202020 -> #242426 subtle vertical gradient)
        using (var bgBrush = new LinearGradientBrush(
            new Rectangle(0, 0, w, h),
            Color.FromArgb(0x23, 0x23, 0x26),
            Color.FromArgb(0x1D, 0x1D, 0x20),
            90f))
        {
            g.FillRectangle(bgBrush, 0, 0, w, h);
        }

        // Subtle inner frame hairline
        using (var borderPen = new Pen(Color.FromArgb(34, 255, 255, 255), 1f))
        {
            g.DrawRectangle(borderPen, 0.5f, 0.5f, w - 1f, h - 1f);
        }

        // Centered high-res "L词" icon
        int iconSize = (int)Math.Round(96 * scale);
        int iconX = (w - iconSize) / 2;
        int iconY = (int)Math.Round(54 * scale);

        if (_iconBitmap is not null)
        {
            g.DrawImage(_iconBitmap, new Rectangle(iconX, iconY, iconSize, iconSize));
        }

        // Bottom centered title + subtle status text (Microsoft Phone Link Fig 8 hierarchy)
        using var titleFont = new Font("Microsoft YaHei UI", 13.5f * scale, FontStyle.Bold, GraphicsUnit.Pixel);
        using var statusFont = new Font("Microsoft YaHei UI", 11f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        using var titleBrush = new SolidBrush(Color.FromArgb(242, 244, 248));
        using var statusBrush = new SolidBrush(Color.FromArgb(148, 152, 162));

        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString("Apple Music 桌面歌词", titleFont, titleBrush, new RectangleF(0, 174 * scale, w, 26 * scale), sf);
        g.DrawString(_statusText, statusFont, statusBrush, new RectangleF(0, 202 * scale, w, 20 * scale), sf);

        // Minimal slim animated loading bar near bottom
        float barW = 116f * scale;
        float barH = Math.Max(2f, 2.5f * scale);
        float barX = (w - barW) / 2f;
        float barY = 236f * scale;

        using (var trackBrush = new SolidBrush(Color.FromArgb(36, 255, 255, 255)))
        {
            g.FillRectangle(trackBrush, barX, barY, barW, barH);
        }

        double phase = (_watch.Elapsed.TotalMilliseconds % 1400.0) / 1400.0;
        float segW = barW * 0.36f;
        float segX = barX + (float)(phase * (barW + segW)) - segW;
        float clipLeft = Math.Max(barX, segX);
        float clipRight = Math.Min(barX + barW, segX + segW);
        if (clipRight > clipLeft)
        {
            using var accentBrush = new SolidBrush(Color.FromArgb(220, 250, 36, 60));
            g.FillRectangle(accentBrush, clipLeft, barY, clipRight - clipLeft, barH);
        }
    }

    private static Bitmap? LoadHighResAppIconBitmap()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var resName = asm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("app.ico", StringComparison.OrdinalIgnoreCase));
            if (resName is null) return null;

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream is null) return null;

            // Parse ICO directory to extract the highest-resolution PNG frame (256x256 "L词") directly!
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            byte[] bytes = ms.ToArray();
            if (bytes.Length >= 22)
            {
                int count = BitConverter.ToUInt16(bytes, 4);
                int bestDim = -1;
                int bestOffset = 0;
                int bestSize = 0;
                for (int i = 0; i < count; i++)
                {
                    int entry = 6 + i * 16;
                    if (entry + 16 > bytes.Length) break;
                    int dim = bytes[entry] == 0 ? 256 : bytes[entry];
                    int size = BitConverter.ToInt32(bytes, entry + 8);
                    int offset = BitConverter.ToInt32(bytes, entry + 12);
                    if (dim > bestDim && offset > 0 && size > 0 && offset + size <= bytes.Length)
                    {
                        bestDim = dim;
                        bestOffset = offset;
                        bestSize = size;
                    }
                }
                // Check PNG signature (0x89 'P' 'N' 'G')
                if (bestSize > 8 && bytes[bestOffset] == 0x89 && bytes[bestOffset + 1] == 0x50)
                {
                    using var pngMs = new MemoryStream(bytes, bestOffset, bestSize);
                    using var img = Image.FromStream(pngMs);
                    return new Bitmap(img);
                }
            }

            ms.Position = 0;
            using var icon = new Icon(ms, 256, 256);
            return icon.ToBitmap();
        }
        catch
        {
            return null;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _animTimer.Stop(); _animTimer.Dispose(); } catch { }
            try { _iconBitmap?.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
