using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace BianLu;

/// <summary>System tray icon with a dark, modern context menu and dynamic recording state.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _menu;
    private readonly Icon _icon;
    private bool _recording;
    private bool _paused;
    private bool _dockVisible = true;
    private bool _disposed;

    public event Action<DockAction>? ActionRequested;
    public event EventHandler? ToggleDockRequested;

    public TrayIcon()
    {
        _icon = LoadIcon();
        _menu = new ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            BackColor = Color.FromArgb(18, 28, 44),
            ForeColor = Color.FromArgb(235, 242, 252),
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point),
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Padding = new Padding(5, 6, 5, 6),
            RenderMode = ToolStripRenderMode.Professional,
            AutoSize = true,
        };
        _menu.Opening += (_, _) => { if (!_disposed) Rebuild(); };
        _notifyIcon = new NotifyIcon
        {
            Icon = _icon,
            Text = "边录 · 悬浮录屏与截图",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _notifyIcon.DoubleClick += (_, _) => ToggleDockRequested?.Invoke(this, EventArgs.Empty);
        Rebuild();
    }

    private static Icon LoadIcon()
    {
        try
        {
            var path = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(path))
            {
                var icon = Icon.ExtractAssociatedIcon(path);
                if (icon != null) return icon;
            }
        }
        catch { /* fallback below */ }
        return CreateFallbackIcon();
    }

    private static Icon CreateFallbackIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var path = RoundRect(new RectangleF(2, 2, 28, 28), 8);
            using var brush = new LinearGradientBrush(new PointF(2, 2), new PointF(30, 30),
                Color.FromArgb(83, 150, 255), Color.FromArgb(25, 205, 213));
            g.FillPath(brush, path);
            using var pen = new Pen(Color.White, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new[] { new PointF(12, 8), new PointF(7.5f, 8), new PointF(7.5f, 12.5f) });
            g.DrawLines(pen, new[] { new PointF(20, 8), new PointF(24.5f, 8), new PointF(24.5f, 12.5f) });
            g.DrawLines(pen, new[] { new PointF(7.5f, 19.5f), new PointF(7.5f, 24), new PointF(12, 24) });
            g.DrawLines(pen, new[] { new PointF(24.5f, 19.5f), new PointF(24.5f, 24), new PointF(20, 24) });
            g.FillEllipse(Brushes.White, 12.5f, 12.5f, 7, 7);
        }
        IntPtr h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { DestroyIcon(h); }
    }

    private static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void SetState(bool recording, bool paused, bool dockVisible)
    {
        _recording = recording;
        _paused = paused;
        _dockVisible = dockVisible;
        Rebuild();
    }

    private void Rebuild()
    {
        if (_disposed) return;
        bool light = ThemeManager.IsLight;
        _menu.BackColor = light ? Color.FromArgb(250, 251, 254) : Color.FromArgb(18, 28, 44);
        _menu.ForeColor = light ? Color.FromArgb(24, 35, 48) : Color.FromArgb(235, 242, 252);
        _menu.SuspendLayout();
        var oldItems = new System.Collections.Generic.List<ToolStripItem>();
        foreach (ToolStripItem item in _menu.Items) oldItems.Add(item);
        _menu.Items.Clear();
        foreach (var old in oldItems) old.Dispose();

        AddHeader("边录 · 悬浮录屏");
        _menu.Items.Add(new ToolStripSeparator());
        if (_recording)
        {
            AddAction(_paused ? "继续录制" : "暂停录制", DockAction.TogglePause, "warning");
            AddAction("停止并保存录屏", DockAction.StopRecording, "danger");
            _menu.Items.Add(new ToolStripSeparator());
            AddAction(_dockVisible ? "隐藏录屏控件" : "显示录屏控件", DockAction.Settings, "toggle", customHandler: () => ToggleDockRequested?.Invoke(this, EventArgs.Empty));
            AddDisabled("录屏进行中，暂不可开始新的截图或录制");
        }
        else
        {
            AddAction(_dockVisible ? "隐藏悬浮球" : "显示悬浮球", DockAction.Settings, "toggle", customHandler: () => ToggleDockRequested?.Invoke(this, EventArgs.Empty));
            _menu.Items.Add(new ToolStripSeparator());
            AddAction("区域截屏", DockAction.RegionScreenshot);
            AddAction("全屏截屏", DockAction.FullScreenshot);
            _menu.Items.Add(new ToolStripSeparator());
            AddAction("区域录屏", DockAction.RegionRecord);
            AddAction("全屏录屏", DockAction.FullRecord);
            _menu.Items.Add(new ToolStripSeparator());
            AddAction("设置", DockAction.Settings);
        }
        _menu.Items.Add(new ToolStripSeparator());
        AddAction("退出边录", DockAction.Exit, "danger");
        AddDisabled("快捷键：Ctrl+Alt+S 截屏 · Ctrl+Alt+R 录屏");
        _menu.ResumeLayout();
    }

    private void AddHeader(string text)
    {
        var item = new ToolStripMenuItem(text)
        {
            Enabled = false,
            Tag = "header",
            Font = new Font(_menu.Font, FontStyle.Bold),
            Padding = new Padding(6, 4, 6, 4),
        };
        _menu.Items.Add(item);
    }

    private void AddDisabled(string text)
    {
        _menu.Items.Add(new ToolStripMenuItem(text)
        {
            Enabled = false,
            Tag = "hint",
            Font = new Font("Microsoft YaHei UI", 8.2f),
            Padding = new Padding(4, 3, 4, 3),
        });
    }

    private void AddAction(string text, DockAction action, string? tag = null, Action? customHandler = null)
    {
        var item = new ToolStripMenuItem(text)
        {
            Tag = tag ?? "action",
            Padding = new Padding(7, 5, 7, 5),
        };
        item.Click += (_, _) =>
        {
            if (customHandler != null) customHandler();
            else ActionRequested?.Invoke(action);
        };
        _menu.Items.Add(item);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _notifyIcon.Visible = false; } catch { }
        _notifyIcon.Dispose();
        _menu.Dispose();
        try { _icon.Dispose(); } catch { }
    }

    private sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable())
        {
            RoundedEdges = false;
        }

        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var b = new SolidBrush(ThemeManager.IsLight ? Color.FromArgb(250, 251, 254) : Color.FromArgb(18, 28, 44));
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var pen = new Pen(ThemeManager.IsLight ? Color.FromArgb(30, 15, 29, 48) : Color.FromArgb(58, 255, 255, 255));
            var r = new Rectangle(0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
            e.Graphics.DrawRectangle(pen, r);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var item = e.Item;
            var rect = new RectangleF(3, 1, item.Width - 6, item.Height - 2);
            using var path = RoundRect(rect, 6);
            Color fill = Color.Transparent;
            if (item.Selected && item.Enabled)
            {
                string tag = item.Tag as string ?? "";
                fill = ThemeManager.IsLight
                    ? (tag == "danger" ? Color.FromArgb(32, 220, 45, 60) : Color.FromArgb(26, 46, 125, 255))
                    : (tag == "danger" ? Color.FromArgb(56, 255, 100, 110) : Color.FromArgb(38, 70, 122));
            }
            else if (item.Tag as string == "header")
            {
                fill = ThemeManager.IsLight ? Color.FromArgb(10, 15, 29, 48) : Color.FromArgb(10, 255, 255, 255);
            }
            if (fill.A > 0)
            {
                using var brush = new SolidBrush(fill);
                g.FillPath(brush, path);
            }
            if (item.Tag as string == "danger" && item.Selected)
            {
                using var pen = new Pen(ThemeManager.IsLight ? Color.FromArgb(100, 210, 55, 66) : Color.FromArgb(90, 255, 110, 118));
                g.DrawPath(pen, path);
            }
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            string tag = e.Item.Tag as string ?? "";
            bool light = ThemeManager.IsLight;
            if (!e.Item.Enabled)
                e.TextColor = light
                    ? (tag == "header" ? Color.FromArgb(80, 94, 112) : Color.FromArgb(119, 132, 151))
                    : (tag == "header" ? Color.FromArgb(172, 191, 220) : Color.FromArgb(99, 121, 151));
            else if (tag == "danger") e.TextColor = light ? Color.FromArgb(186, 40, 52) : Color.FromArgb(255, 148, 154);
            else if (tag == "warning") e.TextColor = light ? Color.FromArgb(148, 93, 0) : Color.FromArgb(246, 207, 143);
            else e.TextColor = light ? Color.FromArgb(24, 35, 48) : Color.FromArgb(235, 242, 252);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            int y = e.Item.Height / 2;
            using var pen = new Pen(ThemeManager.IsLight ? Color.FromArgb(28, 15, 29, 48) : Color.FromArgb(34, 255, 255, 255));
            e.Graphics.DrawLine(pen, 14, y, e.Item.Width - 14, y);
        }

        protected override void OnRenderImageMargin(ToolStripRenderEventArgs e) { }
    }

    private sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => ThemeManager.IsLight ? Color.FromArgb(250, 251, 254) : Color.FromArgb(18, 28, 44);
        public override Color MenuBorder => ThemeManager.IsLight ? Color.FromArgb(30, 15, 29, 48) : Color.FromArgb(58, 255, 255, 255);
        public override Color MenuItemBorder => Color.Transparent;
        public override Color MenuItemSelected => ThemeManager.IsLight ? Color.FromArgb(26, 46, 125, 255) : Color.FromArgb(38, 70, 122);
        public override Color SeparatorDark => ThemeManager.IsLight ? Color.FromArgb(28, 15, 29, 48) : Color.FromArgb(34, 255, 255, 255);
        public override Color SeparatorLight => ThemeManager.IsLight ? Color.FromArgb(28, 15, 29, 48) : Color.FromArgb(34, 255, 255, 255);
        public override Color ImageMarginGradientBegin => ThemeManager.IsLight ? Color.FromArgb(250, 251, 254) : Color.FromArgb(18, 28, 44);
        public override Color ImageMarginGradientMiddle => ThemeManager.IsLight ? Color.FromArgb(250, 251, 254) : Color.FromArgb(18, 28, 44);
        public override Color ImageMarginGradientEnd => ThemeManager.IsLight ? Color.FromArgb(250, 251, 254) : Color.FromArgb(18, 28, 44);
        public override Color MenuStripGradientBegin => ThemeManager.IsLight ? Color.FromArgb(250, 251, 254) : Color.FromArgb(18, 28, 44);
        public override Color MenuStripGradientEnd => ThemeManager.IsLight ? Color.FromArgb(250, 251, 254) : Color.FromArgb(18, 28, 44);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);
}
