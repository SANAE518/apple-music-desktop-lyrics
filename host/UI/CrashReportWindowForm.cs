using System.Drawing;
using System.Drawing.Drawing2D;
using AppleMusicLyrics.Native;
using AppleMusicLyrics.Services;

namespace AppleMusicLyrics.UI;

/// <summary>
/// v1.6 (P0 #3) Independent Non-Click-Through Crash Report Window:
///   - Completely isolated from the main lyrics overlay's OS-level WS_EX_TRANSPARENT click-through state,
///     so even when mouse click-through is locked, every button (×, 打开日志文件夹, 知道了) responds reliably.
///   - Borderless dark rounded card (DWMWCP_ROUND), centered on screen, always above main lyrics window.
/// </summary>
public sealed class CrashReportWindowForm : Form
{
    private readonly CrashReportInfo _report;
    private readonly float _scale;
    private Icon? _windowIcon;

    public event Action? Dismissed;

    public CrashReportWindowForm(CrashReportInfo report, bool matchTopMost)
    {
        _report = report;
        _scale = DeviceDpi / 96f;
        if (_scale < 0.75f || _scale > 4f) _scale = 1f;

        Text = "检测到上次运行异常 — Apple Music 桌面歌词";
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = true;
        TopMost = matchTopMost;
        DoubleBuffered = true;
        BackColor = Color.FromArgb(0x20, 0x23, 0x2A);
        ClientSize = new Size(S(468), S(238));
        Padding = new Padding(S(20), S(16), S(20), S(18));

        _windowIcon = TrayIconManager.LoadEmbeddedIcon("app.ico");
        if (_windowIcon is not null) Icon = _windowIcon;

        BuildContent();
    }

    private int S(int px) => (int)Math.Round(px * _scale);

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ClassStyle |= 0x00020000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Win32Interop.ApplySettingsWindowFrame(Handle);
        // Explicitly guarantee click-through is NEVER set on this window
        Win32Interop.SetClickThrough(Handle, false);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Color.FromArgb(32, 255, 255, 255), 1f);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        e.Graphics.DrawRectangle(pen, 0, 0, ClientSize.Width - 1, ClientSize.Height - 1);
    }

    private void BuildContent()
    {
        var headerPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = S(32),
            BackColor = Color.Transparent
        };

        var titleLbl = new Label
        {
            AutoSize = true,
            Location = new Point(0, S(4)),
            ForeColor = Color.FromArgb(245, 247, 252),
            Font = new Font("Microsoft YaHei UI", 14.5f * _scale, FontStyle.Bold, GraphicsUnit.Pixel),
            Text = "检测到上次运行异常",
            BackColor = Color.Transparent
        };

        var closeBtn = new Button
        {
            Size = new Size(S(28), S(28)),
            Location = new Point(ClientSize.Width - Padding.Horizontal - S(28), S(2)),
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.Transparent,
            ForeColor = Color.FromArgb(196, 204, 218),
            Font = new Font("Segoe UI", 14f * _scale, FontStyle.Regular, GraphicsUnit.Pixel),
            Text = "×",
            Cursor = Cursors.Hand,
            TabStop = false
        };
        closeBtn.FlatAppearance.BorderSize = 0;
        closeBtn.FlatAppearance.MouseOverBackColor = Color.FromArgb(0xC4, 0x2B, 0x1C);
        closeBtn.MouseEnter += (_, _) => closeBtn.ForeColor = Color.White;
        closeBtn.MouseLeave += (_, _) => closeBtn.ForeColor = Color.FromArgb(196, 204, 218);
        closeBtn.Click += (_, _) => DismissAndClose();

        // Allow dragging the dialog by its header bar
        headerPanel.MouseDown += (_, ev) =>
        {
            if (ev.Button == MouseButtons.Left)
            {
                Win32Interop.ReleaseCapture();
                Win32Interop.SendMessage(Handle, Win32Interop.WM_NCLBUTTONDOWN, new IntPtr(Win32Interop.HTCAPTION), IntPtr.Zero);
            }
        };

        headerPanel.Controls.Add(titleLbl);
        headerPanel.Controls.Add(closeBtn);

        // Verbatim required user-facing message (v1.5 / v1.6 Section 2.7)
        var bodyLbl = new Label
        {
            Dock = DockStyle.Top,
            Height = S(58),
            Padding = new Padding(0, S(8), 0, 0),
            ForeColor = Color.FromArgb(228, 234, 244),
            Font = new Font("Microsoft YaHei UI", 13f * _scale, FontStyle.Regular, GraphicsUnit.Pixel),
            Text = "啊哈，似了，请找到作者把以下文件发给他，他会想办法的（）",
            BackColor = Color.Transparent
        };

        var fileBox = new TextBox
        {
            Dock = DockStyle.Top,
            ReadOnly = true,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(0x16, 0x18, 0x1E),
            ForeColor = Color.FromArgb(226, 232, 240),
            Font = new Font("Consolas", 12f * _scale, FontStyle.Regular, GraphicsUnit.Pixel),
            Text = $" {_report.FileName}",
            Height = S(30)
        };

        var hintLbl = new Label
        {
            Dock = DockStyle.Top,
            Height = S(28),
            Padding = new Padding(0, S(6), 0, 0),
            ForeColor = Color.FromArgb(164, 174, 192),
            Font = new Font("Microsoft YaHei UI", 11f * _scale, FontStyle.Regular, GraphicsUnit.Pixel),
            Text = "日志文件已自动脱敏（不含个人登录凭证），点击下方按钮可直接高亮定位。",
            BackColor = Color.Transparent
        };

        var btnPanel = new Panel
        {
            Dock = DockStyle.Bottom,
            Height = S(38),
            BackColor = Color.Transparent
        };

        var okBtn = new Button
        {
            Size = new Size(S(88), S(32)),
            Location = new Point(ClientSize.Width - Padding.Horizontal - S(88), S(4)),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(0x2B, 0x30, 0x3C),
            ForeColor = Color.FromArgb(236, 240, 248),
            Font = new Font("Microsoft YaHei UI", 12f * _scale, FontStyle.Regular, GraphicsUnit.Pixel),
            Text = "知道了",
            Cursor = Cursors.Hand
        };
        okBtn.FlatAppearance.BorderColor = Color.FromArgb(55, 255, 255, 255);
        okBtn.FlatAppearance.BorderSize = 1;
        okBtn.Click += (_, _) => DismissAndClose();

        var openFolderBtn = new Button
        {
            Size = new Size(S(126), S(32)),
            Location = new Point(okBtn.Left - S(136), S(4)),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(0xFA, 0x24, 0x3C),
            ForeColor = Color.White,
            Font = new Font("Microsoft YaHei UI", 12f * _scale, FontStyle.Bold, GraphicsUnit.Pixel),
            Text = "打开日志文件夹",
            Cursor = Cursors.Hand
        };
        openFolderBtn.FlatAppearance.BorderSize = 0;
        openFolderBtn.Click += (_, _) => AppLogger.OpenLogsFolderAndSelect(_report.FileName);

        btnPanel.Controls.Add(openFolderBtn);
        btnPanel.Controls.Add(okBtn);

        // WinForms Dock order: add bottom-to-top for Top-docked stack
        Controls.Add(btnPanel);
        Controls.Add(hintLbl);
        Controls.Add(fileBox);
        Controls.Add(bodyLbl);
        Controls.Add(headerPanel);
    }

    private void DismissAndClose()
    {
        AppLogger.ClearPendingCrashReport();
        Dismissed?.Invoke();
        if (!IsDisposed) Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _windowIcon?.Dispose(); } catch { }
            _windowIcon = null;
        }
        base.Dispose(disposing);
    }
}
