using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace BianLu;

/// <summary>
/// Full-virtual-screen WinForms capture overlay. It paints an already-captured desktop bitmap, dims the part
/// outside the selection and offers a confirm button for either taking a screenshot or starting a recording.
/// All selection coordinates are physical pixels, so the result is independent of DPI scaling.
/// </summary>
public sealed class RegionSelectorForm : Form
{
    private enum SelectionState { None, Dragging, Selected }

    private readonly Bitmap _background;
    private readonly Rectangle _virtualBounds;
    private readonly bool _recordMode;
    private readonly Color _accent;
    private readonly string _primaryText;
    private readonly string _hintText;
    private SelectionState _state = SelectionState.None;
    private Point _dragStart;
    private Point _dragCurrent;
    private Point _mouse;
    private Rectangle _selection;
    private Rectangle _dragMonitor = Rectangle.Empty;
    private bool _mouseInside;
    private Rectangle _hoverWindow = Rectangle.Empty;
    private Rectangle _windowAtPress = Rectangle.Empty;

    private float _scale = 1f;
    private int _fontDpi = -1;
    private Font _fontHint = null!;
    private Font _fontButton = null!;
    private Font _fontButtonSmall = null!;
    private Font _fontBadge = null!;
    private Font _fontFooter = null!;

    private Rectangle _toolbarBounds;
    private Rectangle _primaryButton;
    private Rectangle _cancelButton;
    private Rectangle _primaryMonitorInClient;
    private bool _hoverPrimary;
    private bool _hoverCancel;

    public Rectangle SelectedScreenRect { get; private set; }
    public bool Confirmed { get; private set; }
    private int ClientWidth => ClientSize.Width;
    private int ClientHeight => ClientSize.Height;

    public RegionSelectorForm(Bitmap background, Rectangle virtualBounds, bool recordMode)
    {
        _background = background ?? throw new ArgumentNullException(nameof(background));
        _virtualBounds = virtualBounds;
        _recordMode = recordMode;
        _accent = recordMode ? Color.FromArgb(255, 98, 108) : Color.FromArgb(74, 150, 255);
        _primaryText = recordMode ? "录制此区域" : "截取此区域";
        _hintText = recordMode
            ? "拖动鼠标，框选要录制的屏幕区域"
            : "悬停窗口单击左键截取 · 按住左键拖动可自选区域";

        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        Bounds = _virtualBounds;
        TopMost = true;
        ShowInTaskbar = AppRuntime.CuaDebug;
        KeyPreview = true;
        BackColor = Color.Black;
        Text = recordMode ? "边录 - 选择录制区域" : "边录 - 选择截图区域";
        Cursor = Cursors.Cross;
        DoubleBuffered = true;

        var primary = Screen.PrimaryScreen?.Bounds ?? _virtualBounds;
        _primaryMonitorInClient = new Rectangle(primary.X - _virtualBounds.X, primary.Y - _virtualBounds.Y, primary.Width, primary.Height);
        EnsureFonts();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Bounds = _virtualBounds;
        EnsureFonts();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Bounds = _virtualBounds;
        Activate();
        Focus();
        Invalidate();
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        // The whole background is painted in OnPaint to avoid a flash.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        EnsureFonts();
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        float s = _scale;

        g.DrawImageUnscaled(_background, 0, 0);
        using (var dim = new SolidBrush(Color.FromArgb(118, 5, 10, 20)))
            g.FillRectangle(dim, ClientRectangle);

        if (_state == SelectionState.None)
        {
            if (!_recordMode && !_hoverWindow.IsEmpty) DrawWindowHover(g, _hoverWindow, s);
            DrawTopHint(g, s);
            DrawFooter(g, s);
            if ((_recordMode || _hoverWindow.IsEmpty) && _mouseInside) DrawCrosshair(g, _mouse, s);
            return;
        }

        var sel = _selection;
        if (sel.Width > 0 && sel.Height > 0)
        {
            var src = Rectangle.Intersect(sel, new Rectangle(0, 0, _background.Width, _background.Height));
            if (src.Width > 0 && src.Height > 0)
            {
                g.DrawImage(_background, new Rectangle(src.X, src.Y, src.Width, src.Height), src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel);
            }
            DrawRuleOfThirds(g, sel, s);
            DrawSelectionFrame(g, sel, s);
            DrawSizeBadge(g, sel, s);
        }

        if (_state == SelectionState.Selected)
        {
            DrawToolbar(g, s);
            DrawFooter(g, s);
        }
        else if (_mouseInside)
        {
            DrawCrosshair(g, _mouse, s);
        }
    }

    private void DrawWindowHover(Graphics g, Rectangle sel, float s)
    {
        var src = Rectangle.Intersect(sel, new Rectangle(0, 0, _background.Width, _background.Height));
        if (src.Width <= 0 || src.Height <= 0) return;
        g.DrawImage(_background, new Rectangle(src.X, src.Y, src.Width, src.Height),
            src.X, src.Y, src.Width, src.Height, GraphicsUnit.Pixel);
        DrawSelectionFrame(g, sel, s);
        DrawSizeBadge(g, sel, s);
    }

    private void EnsureFonts()
    {
        int dpi = DeviceDpi > 0 ? DeviceDpi : 96;
        if (_fontDpi == dpi && _fontHint != null) return;
        _fontDpi = dpi;
        _scale = dpi / 96f;
        _fontHint?.Dispose();
        _fontButton?.Dispose();
        _fontButtonSmall?.Dispose();
        _fontBadge?.Dispose();
        _fontFooter?.Dispose();
        _fontHint = new Font("Microsoft YaHei UI", 14.2f * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
        _fontButton = new Font("Microsoft YaHei UI", 13.2f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
        _fontButtonSmall = new Font("Microsoft YaHei UI", 12.2f * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
        _fontBadge = new Font("Microsoft YaHei UI", 12f * _scale, FontStyle.Bold, GraphicsUnit.Pixel);
        _fontFooter = new Font("Microsoft YaHei UI", 11.5f * _scale, FontStyle.Regular, GraphicsUnit.Pixel);
    }

    private void DrawTopHint(Graphics g, float s)
    {
        int pad = (int)Math.Round(38 * s);
        int textW = TextRenderer.MeasureText(g, _hintText, _fontHint, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine).Width;
        int h = (int)Math.Round(46 * s);
        int w = textW + pad + (int)Math.Round(24 * s);
        int cx = _primaryMonitorInClient.X + _primaryMonitorInClient.Width / 2;
        int y = _primaryMonitorInClient.Y + (int)Math.Round(64 * s);
        var pill = new Rectangle(cx - w / 2, y, w, h);
        using (var shadow = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
        using (var path = RoundRect(new RectangleF(pill.X + 2 * s, pill.Y + 4 * s, pill.Width, pill.Height), 23 * s))
            g.FillPath(shadow, path);
        using (var bg = new SolidBrush(Color.FromArgb(238, 14, 23, 38)))
        using (var path = RoundRect(pill, 23 * s))
        using (var border = new Pen(Color.FromArgb(52, 255, 255, 255), 1f * s))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }
        DrawCropGlyph(g, new RectangleF(pill.X + 17 * s, pill.Y + (h - 18 * s) / 2f, 18 * s, 18 * s), s, _accent, 1.8f);
        TextRenderer.DrawText(g, _hintText, _fontHint,
            new Rectangle(pill.X + (int)Math.Round(42 * s), pill.Y, w - (int)Math.Round(46 * s), h),
            Color.FromArgb(244, 248, 255), TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.Left);
    }

    private void DrawFooter(Graphics g, float s)
    {
        string text = _recordMode
            ? "Enter 确认   ·   Esc 取消   ·   右键重选"
            : _state == SelectionState.Selected
                ? "Enter 确认   ·   Esc 取消   ·   右键退出"
                : "单击左键截取窗口   ·   按住左键拖动自选区域   ·   右键退出";
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter;
        var size = TextRenderer.MeasureText(g, text, _fontFooter, new Size(int.MaxValue, int.MaxValue), flags);
        var rect = new Rectangle(_primaryMonitorInClient.X + (_primaryMonitorInClient.Width - size.Width) / 2,
            _primaryMonitorInClient.Bottom - (int)Math.Round(40 * s), size.Width + 8, size.Height + 4);
        // soft dark shadow for readability on bright desktops
        TextRenderer.DrawText(g, text, _fontFooter, new Rectangle(rect.X + 1, rect.Y + 1, rect.Width, rect.Height),
            Color.FromArgb(120, 0, 0, 0), flags);
        TextRenderer.DrawText(g, text, _fontFooter, rect, Color.FromArgb(232, 238, 249), flags);
    }

    private void DrawCrosshair(Graphics g, Point p, float s)
    {
        using var pen = new Pen(Color.FromArgb(115, _accent), Math.Max(1f, 1f * s));
        g.DrawLine(pen, p.X, 0, p.X, ClientHeight);
        g.DrawLine(pen, 0, p.Y, ClientWidth, p.Y);
        using var outer = new SolidBrush(Color.FromArgb(235, _accent));
        using var inner = new SolidBrush(Color.FromArgb(250, 255, 255, 255));
        float r = 5.5f * s;
        g.FillEllipse(outer, p.X - r, p.Y - r, r * 2, r * 2);
        g.FillEllipse(inner, p.X - 2.2f * s, p.Y - 2.2f * s, 4.4f * s, 4.4f * s);
    }

    private void DrawRuleOfThirds(Graphics g, Rectangle sel, float s)
    {
        using var pen = new Pen(Color.FromArgb(62, 255, 255, 255), Math.Max(1f, s));
        for (int i = 1; i <= 2; i++)
        {
            int x = sel.Left + sel.Width * i / 3;
            int y = sel.Top + sel.Height * i / 3;
            g.DrawLine(pen, x, sel.Top + 1, x, sel.Bottom - 1);
            g.DrawLine(pen, sel.Left + 1, y, sel.Right - 1, y);
        }
    }

    private void DrawSelectionFrame(Graphics g, Rectangle sel, float s)
    {
        var outer = Rectangle.Inflate(sel, 1, 1);
        using (var glow = new Pen(Color.FromArgb(65, _accent), 6f * s))
        {
            glow.LineJoin = LineJoin.Miter;
            g.DrawRectangle(glow, outer);
        }
        using (var dark = new Pen(Color.FromArgb(125, 0, 0, 0), 3.2f * s))
            g.DrawRectangle(dark, outer);
        using (var line = new Pen(_accent, 2.1f * s) { Alignment = PenAlignment.Inset })
            g.DrawRectangle(line, outer);
        using var white = new SolidBrush(Color.FromArgb(248, 255, 255, 255));
        float hs = 6.5f * s;
        DrawCornerHandle(g, white, new PointF(sel.Left, sel.Top), hs);
        DrawCornerHandle(g, white, new PointF(sel.Right, sel.Top), hs);
        DrawCornerHandle(g, white, new PointF(sel.Left, sel.Bottom), hs);
        DrawCornerHandle(g, white, new PointF(sel.Right, sel.Bottom), hs);
    }

    private void DrawCornerHandle(Graphics g, Brush fill, PointF p, float half)
    {
        // small L-shaped accent brackets outside the corners are purely decorative here
        float s = half / 6.5f;
        var r = new RectangleF(p.X - 1.2f * s, p.Y - 1.2f * s, 2.4f * s, 2.4f * s);
        g.FillRectangle(fill, r);
    }

    private void DrawSizeBadge(Graphics g, Rectangle sel, float s)
    {
        string text = $"{sel.Width} × {sel.Height}";
        var flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter;
        var textSize = TextRenderer.MeasureText(g, text, _fontBadge, new Size(int.MaxValue, int.MaxValue), flags);
        int w = textSize.Width + (int)Math.Round(24 * s);
        int h = (int)Math.Round(30 * s);
        int x = sel.Left;
        int y = sel.Top - h - (int)Math.Round(9 * s);
        if (y < 4) y = sel.Top + (int)Math.Round(9 * s);
        x = Math.Clamp(x, 6, Math.Max(6, ClientWidth - w - 6));
        var badge = new Rectangle(x, y, w, h);
        using (var bg = new SolidBrush(Color.FromArgb(234, 14, 22, 36)))
        using (var path = RoundRect(badge, 9 * s))
        using (var border = new Pen(Color.FromArgb(72, _accent), 1f * s))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }
        TextRenderer.DrawText(g, text, _fontBadge, badge, Color.FromArgb(248, 251, 255), flags);
    }

    private void UpdateToolbarLayout()
    {
        if (_state != SelectionState.Selected) return;
        float s = _scale;
        var primaryFlags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter;
        int primaryTextW = TextRenderer.MeasureText(_primaryText, _fontButton, new Size(int.MaxValue, int.MaxValue), primaryFlags).Width;
        int cancelTextW = TextRenderer.MeasureText("取消", _fontButtonSmall, new Size(int.MaxValue, int.MaxValue), primaryFlags).Width;
        int btnH = (int)Math.Round(38 * s);
        int pad = (int)Math.Round(5 * s);
        int gap = (int)Math.Round(6 * s);
        int primaryW = Math.Max((int)Math.Round(118 * s), primaryTextW + (int)Math.Round(42 * s));
        int cancelW = Math.Max((int)Math.Round(64 * s), cancelTextW + (int)Math.Round(28 * s));
        int toolW = pad * 2 + primaryW + gap + cancelW;
        int toolH = btnH + pad * 2;
        int x = _selection.Left + (_selection.Width - toolW) / 2;
        x = Math.Clamp(x, (int)(8 * s), Math.Max((int)(8 * s), ClientWidth - toolW - (int)(8 * s)));
        int y = _selection.Bottom + (int)Math.Round(12 * s);
        if (y + toolH > ClientHeight - (int)(10 * s))
            y = _selection.Top - toolH - (int)Math.Round(12 * s);
        y = Math.Clamp(y, (int)(8 * s), Math.Max((int)(8 * s), ClientHeight - toolH - (int)(8 * s)));
        _toolbarBounds = new Rectangle(x, y, toolW, toolH);
        _primaryButton = new Rectangle(x + pad, y + pad, primaryW, btnH);
        _cancelButton = new Rectangle(_primaryButton.Right + gap, y + pad, cancelW, btnH);
    }

    private void DrawToolbar(Graphics g, float s)
    {
        UpdateToolbarLayout();
        var t = _toolbarBounds;
        // Shadow
        using (var shadow = new SolidBrush(Color.FromArgb(78, 0, 0, 0)))
        using (var path = RoundRect(new RectangleF(t.X + 2 * s, t.Y + 5 * s, t.Width, t.Height), t.Height / 2f))
            g.FillPath(shadow, path);
        using (var bg = new SolidBrush(Color.FromArgb(246, 15, 23, 38)))
        using (var path = RoundRect(t, t.Height / 2f))
        using (var border = new Pen(Color.FromArgb(56, 255, 255, 255), 1f * s))
        {
            g.FillPath(bg, path);
            g.DrawPath(border, path);
        }

        // Primary action button with subtle vertical gradient.
        var p = _primaryButton;
        using (var gp = RoundRect(p, p.Height / 2f))
        using (var grad = new LinearGradientBrush(new Rectangle(p.X, p.Y - 1, p.Width, p.Height + 2),
                   Lighten(_accent, 0.18f), Darken(_accent, 0.08f), LinearGradientMode.Vertical))
        {
            g.FillPath(grad, gp);
            using var border = new Pen(Color.FromArgb(110, 255, 255, 255), 1f * s);
            g.DrawPath(border, gp);
        }
        var pf = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter;
        TextRenderer.DrawText(g, _primaryText, _fontButton, _primaryButton, Color.White, pf);

        var c = _cancelButton;
        if (_hoverCancel)
        {
            using var hover = new SolidBrush(Color.FromArgb(32, 255, 255, 255));
            using var cp = RoundRect(c, c.Height / 2f);
            g.FillPath(hover, cp);
        }
        TextRenderer.DrawText(g, "取消", _fontButtonSmall, c,
            _hoverCancel ? Color.White : Color.FromArgb(224, 232, 245), pf);
    }

    private void DrawCropGlyph(Graphics g, RectangleF r, float s, Color color, float thickness)
    {
        using var pen = new Pen(color, thickness * s) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float x = r.X, y = r.Y, w = r.Width, h = r.Height;
        float a = w * 0.31f;
        // TL
        g.DrawLines(pen, new[] { new PointF(x + a, y), new PointF(x, y), new PointF(x, y + a) });
        // TR
        g.DrawLines(pen, new[] { new PointF(x + w - a, y), new PointF(x + w, y), new PointF(x + w, y + a) });
        // BL
        g.DrawLines(pen, new[] { new PointF(x, y + h - a), new PointF(x, y + h), new PointF(x + a, y + h) });
        // BR
        g.DrawLines(pen, new[] { new PointF(x + w, y + h - a), new PointF(x + w, y + h), new PointF(x + w - a, y + h) });
        using var dot = new SolidBrush(color);
        float d = w * 0.24f;
        g.FillEllipse(dot, x + (w - d) / 2f, y + (h - d) / 2f, d, d);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _mouse = e.Location;
        _mouseInside = true;
        if (e.Button == MouseButtons.Right)
        {
            if (!_recordMode)
            {
                CancelAndClose();
                return;
            }
            if (_state == SelectionState.Selected || _state == SelectionState.Dragging)
            {
                ResetSelection();
            }
            else
            {
                CancelAndClose();
            }
            return;
        }
        if (e.Button != MouseButtons.Left) return;
        if (_state == SelectionState.Selected)
        {
            if (_primaryButton.Contains(e.Location))
            {
                ConfirmSelection();
                return;
            }
            if (_cancelButton.Contains(e.Location))
            {
                ResetSelection();
                return;
            }
        }
        _windowAtPress = (!_recordMode && _state == SelectionState.None) ? _hoverWindow : Rectangle.Empty;
        _state = SelectionState.Dragging;
        _dragStart = e.Location;
        _dragCurrent = e.Location;
        _selection = Rectangle.Empty;
        try
        {
            var screenPoint = new Point(_virtualBounds.X + e.X, _virtualBounds.Y + e.Y);
            var screenBounds = Screen.FromPoint(screenPoint).Bounds;
            _dragMonitor = new Rectangle(screenBounds.X - _virtualBounds.X, screenBounds.Y - _virtualBounds.Y,
                screenBounds.Width, screenBounds.Height);
        }
        catch
        {
            _dragMonitor = new Rectangle(0, 0, ClientWidth, ClientHeight);
        }
        _primaryButton = Rectangle.Empty;
        _cancelButton = Rectangle.Empty;
        Cursor = Cursors.Cross;
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _mouse = e.Location;
        _mouseInside = true;
        if (_state == SelectionState.Dragging && (e.Button & MouseButtons.Left) != 0)
        {
            _dragCurrent = e.Location;
            _selection = Rectangle.Intersect(NormalizeRect(_dragStart, _dragCurrent), _dragMonitor);
            Invalidate();
            return;
        }
        if (_state == SelectionState.Selected)
        {
            bool hp = _primaryButton.Contains(e.Location);
            bool hc = _cancelButton.Contains(e.Location);
            if (hp != _hoverPrimary || hc != _hoverCancel)
            {
                _hoverPrimary = hp;
                _hoverCancel = hc;
                Invalidate();
            }
            Cursor = hp || hc ? Cursors.Hand : Cursors.Cross;
        }
        else
        {
            Cursor = Cursors.Cross;
            if (_state == SelectionState.None)
            {
                if (!_recordMode) UpdateHoverWindow(e.Location);
                Invalidate();
            }
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        if (_state != SelectionState.Dragging) return;
        _dragCurrent = e.Location;
        float s = _scale;
        var dragRect = NormalizeRect(_dragStart, _dragCurrent);
        int clickSlop = Math.Max(4, (int)Math.Round(6 * s));
        if (!_recordMode && !_windowAtPress.IsEmpty &&
            dragRect.Width <= clickSlop && dragRect.Height <= clickSlop)
        {
            // A simple left click on a hovered window captures that window immediately.
            ConfirmClientRect(_windowAtPress);
            return;
        }
        _selection = Rectangle.Intersect(dragRect, _dragMonitor);
        if (_selection.Width >= 24 * s && _selection.Height >= 24 * s)
        {
            _state = SelectionState.Selected;
            UpdateToolbarLayout();
        }
        else
        {
            ResetSelection();
        }
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _mouseInside = false;
        _hoverPrimary = false;
        _hoverCancel = false;
        if (!_recordMode && _state == SelectionState.None) _hoverWindow = Rectangle.Empty;
        Invalidate();
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _mouseInside = true;
        if (!_recordMode && _state == SelectionState.None) UpdateHoverWindow(PointToClient(System.Windows.Forms.Cursor.Position));
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button == MouseButtons.Left && _state == SelectionState.Selected && _selection.Contains(e.Location))
            ConfirmSelection();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            if (_state == SelectionState.None) CancelAndClose();
            else ResetSelection();
            e.Handled = true;
        }
        else if (e.KeyCode == Keys.Enter)
        {
            if (_state == SelectionState.Selected) ConfirmSelection();
            e.Handled = true;
        }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        base.OnFormClosed(e);
    }

    private void ResetSelection()
    {
        _state = SelectionState.None;
        _selection = Rectangle.Empty;
        _primaryButton = Rectangle.Empty;
        _cancelButton = Rectangle.Empty;
        _hoverPrimary = false;
        _hoverCancel = false;
        _windowAtPress = Rectangle.Empty;
        if (!_recordMode) _hoverWindow = Rectangle.Empty;
        Cursor = Cursors.Cross;
        Invalidate();
    }

    private void UpdateHoverWindow(Point clientPoint)
    {
        if (_recordMode || _state != SelectionState.None) return;
        var screenPoint = new Point(_virtualBounds.X + clientPoint.X, _virtualBounds.Y + clientPoint.Y);
        var screenRect = WindowHitTest.FindWindowRectAt(screenPoint, _virtualBounds);
        var clientRect = Rectangle.Empty;
        if (!screenRect.IsEmpty)
        {
            screenRect = Rectangle.Intersect(screenRect, _virtualBounds);
            screenRect.Offset(-_virtualBounds.X, -_virtualBounds.Y);
            if (screenRect.Width >= 24 && screenRect.Height >= 24) clientRect = screenRect;
        }
        if (clientRect != _hoverWindow)
        {
            _hoverWindow = clientRect;
#if DEBUG
            Log.Info($"悬停窗口：{WindowHitTest.LastMatch} → 客户端 {clientRect}");
#endif
            Invalidate();
        }
    }

    private void ConfirmSelection()
    {
        if (_state == SelectionState.Selected) ConfirmClientRect(_selection);
    }

    private void ConfirmClientRect(Rectangle clientRect)
    {
        if (clientRect.Width < 2 || clientRect.Height < 2) return;
        SelectedScreenRect = new Rectangle(clientRect.X + _virtualBounds.X, clientRect.Y + _virtualBounds.Y,
            clientRect.Width, clientRect.Height);
        Confirmed = true;
        DialogResult = DialogResult.OK;
        Close();
    }

    private void CancelAndClose()
    {
        Confirmed = false;
        DialogResult = DialogResult.Cancel;
        Close();
    }

    private static Rectangle NormalizeRect(Point a, Point b)
    {
        int x = Math.Min(a.X, b.X), y = Math.Min(a.Y, b.Y);
        int w = Math.Abs(a.X - b.X), h = Math.Abs(a.Y - b.Y);
        return new Rectangle(x, y, w, h);
    }

    private static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        float d = Math.Max(0.5f, Math.Min(radius * 2f, Math.Min(r.Width, r.Height)));
        var path = new GraphicsPath();
        if (r.Width <= 0 || r.Height <= 0) return path;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static Color Lighten(Color c, float amount)
    {
        return Color.FromArgb(c.A, (int)Math.Min(255, c.R + (255 - c.R) * amount), (int)Math.Min(255, c.G + (255 - c.G) * amount), (int)Math.Min(255, c.B + (255 - c.B) * amount));
    }

    private static Color Darken(Color c, float amount)
    {
        return Color.FromArgb(c.A, (int)Math.Max(0, c.R * (1 - amount)), (int)Math.Max(0, c.G * (1 - amount)), (int)Math.Max(0, c.B * (1 - amount)));
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _fontHint?.Dispose();
            _fontButton?.Dispose();
            _fontButtonSmall?.Dispose();
            _fontBadge?.Dispose();
            _fontFooter?.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// Finds the topmost visible application window under a screen point without using WindowFromPoint (which
/// would always hit our own full-screen capture overlay). Windows are enumerated in Z-order, cloaked UWP
/// windows are skipped, and DWM extended frame bounds are used where available so the preview matches the
/// visible window rather than its invisible resize shadow.
/// </summary>
internal static class WindowHitTest
{
    public static string LastMatch { get; private set; } = "";

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    public static Rectangle FindWindowRectAt(Point screenPoint, Rectangle desktopBounds)
    {
        Rectangle found = Rectangle.Empty;
        uint ownPid = (uint)Environment.ProcessId;
        EnumWindowsProc callback = (hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == ownPid) return true;
            if (IsCloaked(hwnd)) return true;

            if (!TryGetFrame(hwnd, out RECT rect)) return true;
            if (rect.Right - rect.Left < 24 || rect.Bottom - rect.Top < 24) return true;
            if (screenPoint.X < rect.Left || screenPoint.X >= rect.Right ||
                screenPoint.Y < rect.Top || screenPoint.Y >= rect.Bottom) return true;

            found = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            var cls = new StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            LastMatch = $"hwnd=0x{hwnd.ToInt64():X} pid={pid} class={cls} title={title} rect={found.X},{found.Y} {found.Width}x{found.Height}";
            return false;
        };
        EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return found.IsEmpty ? Rectangle.Empty : Rectangle.Intersect(found, desktopBounds);
    }

    private static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            int hr = DwmGetWindowAttributeInt(hwnd, 14 /* DWMWA_CLOAKED */, out int cloaked,
                Marshal.SizeOf(typeof(int)));
            return hr == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetFrame(IntPtr hwnd, out RECT rect)
    {
        try
        {
            int hr = DwmGetWindowAttributeRect(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out rect,
                Marshal.SizeOf(typeof(RECT)));
            if (hr == 0 && rect.Right > rect.Left && rect.Bottom > rect.Top) return true;
        }
        catch
        {
            // fall through to GetWindowRect
        }
        return GetWindowRect(hwnd, out rect);
    }

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder buffer, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder buffer, int capacity);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int attribute, out int value, int size);

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int DwmGetWindowAttributeRect(IntPtr hwnd, int attribute, out RECT value, int size);
}
