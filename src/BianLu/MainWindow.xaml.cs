using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace BianLu;

public partial class MainWindow : Window
{
    private const double BaseOrbSize = 50;
    private const double Shadow = 10;
    private const double EdgeGap = 8;
    private const double FlyoutWidth = 132;
    private const double FlyoutHeight = 258;
    private const double FlyoutGap = 8;
    private double _orbSize = BaseOrbSize;
    private double CollapsedWidth => Shadow + _orbSize + Shadow; // 70 at 100%
    private double CollapsedHeight => Shadow + _orbSize + Shadow; // 70 at 100%
    private double ExpandedWidth => Shadow + FlyoutWidth + FlyoutGap + _orbSize + Shadow; // 210 at 100%
    private const double ExpandedHeight = FlyoutHeight + Shadow * 2; // 278

    private enum ViewState
    {
        IdleCollapsed,
        IdleExpanded,
    }

    private sealed class BoundsAnimation
    {
        public int Token;
        public Stopwatch Clock = new();
        public double DurationMs;
        public Rect From;
        public Rect To;
        public Action? Completed;
    }

    private IntPtr _hwnd;
    private HwndSource? _source;
    private ViewState _view = ViewState.IdleCollapsed;
    private bool _targetExpanded;
    private DockSide _side = DockSide.Right;
    private double _dockY = 0.5;
    private bool _allowClose;
    private bool _loaded;
    private int _hoverToken;
    private int _suppressHoverUntil;
    private bool _dragCandidate;
    private bool _dragging;
    private Native.POINT _dragStartCursor;
    private int _dragOffsetX;
    private int _dragOffsetY;
    private BoundsAnimation? _animation;
    private DispatcherTimer? _animTimer;
    private int _animToken;
    private double _surfaceOpacity = 1.0;

    public event EventHandler<DockAction>? ActionRequested;
    public event EventHandler? PlacementChanged;

    public DockSide DockEdge => _side;
    public double DockY => _dockY;
    public bool IsInExpandedState => _targetExpanded;
    public bool IsHidden => Visibility != Visibility.Visible;

    public MainWindow(DockSide side, double dockY)
    {
        ThemeManager.EnsureInitialized();
        InitializeComponent();
        if (AppRuntime.CuaDebug)
        {
            ShowInTaskbar = true;
            ShowActivated = true;
        }
        _side = side;
        _dockY = Math.Clamp(dockY, 0.02, 0.98);
        BuildMenu();
        Root.MouseEnter += Root_MouseEnter;
        Root.MouseLeave += Root_MouseLeave;
        OrbHost.PreviewMouseLeftButtonDown += OrbHost_PreviewMouseLeftButtonDown;
        PreviewMouseMove += Window_PreviewMouseMove;
        PreviewMouseLeftButtonUp += Window_PreviewMouseLeftButtonUp;
        LostMouseCapture += Window_LostMouseCapture;
        Loaded += Window_Loaded;
        Closing += Window_Closing;

        // Pre-position roughly where the dock will appear so the very first frame is not at (0,0).
        var wa = SystemParameters.WorkArea;
        Left = _side == DockSide.Right ? wa.Right - (CollapsedWidth + EdgeGap) : wa.Left + EdgeGap;
        Top = wa.Top + Math.Max(16, wa.Height * _dockY - CollapsedHeight / 2.0);
        UpdateCanvasLayout(CollapsedWidth);
        ApplySurfaceOpacity();
        ThemeManager.Register(this, ApplySurfaceOpacity);
    }

    public void ConfigurePlacement(DockSide side, double dockY)
    {
        _side = side;
        _dockY = Math.Clamp(dockY, 0.02, 0.98);
    }

    public void AllowClose() => _allowClose = true;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
        if (AppRuntime.CuaDebug)
        {
            long dbgStyle = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            dbgStyle &= ~(long)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            dbgStyle |= Native.WS_EX_APPWINDOW;
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(dbgStyle));
            return;
        }
        IntPtr ex = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE);
        long style = ex.ToInt64();
        style |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        style &= ~Native.WS_EX_APPWINDOW;
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(style));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE && !AppRuntime.CuaDebug)
        {
            handled = true;
            return new IntPtr(Native.MA_NOACTIVATE);
        }
        if (msg == Native.WM_DPICHANGED)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                PlaceImmediate(_targetExpanded ? ViewState.IdleExpanded : ViewState.IdleCollapsed);
            }));
        }
        return IntPtr.Zero;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _loaded = true;
        PlaceImmediate(_targetExpanded ? ViewState.IdleExpanded : ViewState.IdleCollapsed);
        _suppressHoverUntil = Environment.TickCount + 350;
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose) e.Cancel = true;
    }

    private void Window_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_dragging) EndDrag(commitPlacement: true);
    }

    private void Root_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_view != ViewState.IdleCollapsed || _dragging || _dragCandidate) return;
        if (Environment.TickCount < _suppressHoverUntil) return;
        int token = ++_hoverToken;
        _ = HoverOpenAsync(token);
    }

    private async System.Threading.Tasks.Task HoverOpenAsync(int token)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(190);
        }
        catch
        {
            return;
        }
        if (token != _hoverToken || !_loaded) return;
        if (_view != ViewState.IdleCollapsed || _dragging || _dragCandidate || _targetExpanded) return;
        if (Environment.TickCount < _suppressHoverUntil) return;
        if (!IsMouseOver) return;
        SetExpanded(true, immediate: false);
    }

    private void Root_MouseLeave(object sender, MouseEventArgs e)
    {
        int token = ++_hoverToken;
        if (_view != ViewState.IdleExpanded || _dragging || _dragCandidate || !_targetExpanded) return;
        _ = HoverCloseAsync(token);
    }

    private async System.Threading.Tasks.Task HoverCloseAsync(int token)
    {
        try
        {
            await System.Threading.Tasks.Task.Delay(360);
        }
        catch
        {
            return;
        }
        if (token != _hoverToken || !_loaded) return;
        if (_view != ViewState.IdleExpanded || _dragging || _dragCandidate) return;
        if (IsMouseOver) return;
        SetExpanded(false, immediate: false);
    }

    private void CancelHover()
    {
        _hoverToken++;
    }

    private void OrbHost_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_view != ViewState.IdleCollapsed && _view != ViewState.IdleExpanded) return;
        if (e.ChangedButton != MouseButton.Left) return;
        CancelHover();
        _dragCandidate = true;
        _dragging = false;
        Native.GetCursorPos(out _dragStartCursor);
        e.Handled = true;
    }

    private void Window_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragCandidate || e.LeftButton != MouseButtonState.Pressed) return;
        if (_view != ViewState.IdleCollapsed && _view != ViewState.IdleExpanded) return;
        if (!Native.GetCursorPos(out var p)) return;
        int dx = p.X - _dragStartCursor.X;
        int dy = p.Y - _dragStartCursor.Y;
        if (!_dragging)
        {
            if (dx * dx + dy * dy < 36) return;
            BeginDrag();
        }
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, p.X - _dragOffsetX, p.Y - _dragOffsetY, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        e.Handled = true;
    }

    private void BeginDrag()
    {
        CancelHover();
        if (_targetExpanded || _view == ViewState.IdleExpanded)
            SetExpanded(false, immediate: true);
        _animation = null;
        if (_animTimer != null) _animTimer.Stop();
        _animToken++;
        _dragging = true;
        Native.GetCursorPos(out var p);
        Native.GetWindowRect(_hwnd, out var r);
        _dragOffsetX = p.X - r.Left;
        _dragOffsetY = p.Y - r.Top;
        _dragStartCursor = p;
        OrbHost.Cursor = Cursors.SizeAll;
        if (!OrbHost.IsMouseCaptured) Mouse.Capture(OrbHost, CaptureMode.Element);
    }

    private void Window_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragCandidate) return;
        _dragCandidate = false;
        if (_dragging)
        {
            EndDrag(commitPlacement: true);
            e.Handled = true;
            return;
        }
        if (_view == ViewState.IdleCollapsed && !_targetExpanded)
        {
            SetExpanded(true, immediate: false);
            e.Handled = true;
        }
    }

    private void EndDrag(bool commitPlacement)
    {
        if (!_dragging) return;
        _dragging = false;
        if (OrbHost.IsMouseCaptured) Mouse.Capture(null);
        OrbHost.Cursor = Cursors.Hand;
        if (!commitPlacement)
        {
            PlaceImmediate(ViewState.IdleCollapsed);
            return;
        }
        Native.GetWindowRect(_hwnd, out var r);
        var rect = r.ToRectangle();
        var (monitor, work) = Native.GetMonitorRectanglesFromRectangle(rect);
        double scale = Native.GetScale(_hwnd);
        double centerX = rect.Left + rect.Width / 2.0;
        _side = centerX < monitor.Left + monitor.Width / 2.0 ? DockSide.Left : DockSide.Right;
        double orbCenterY = rect.Top + Shadow * scale + _orbSize * scale / 2.0;
        _dockY = Math.Clamp((orbCenterY - work.Top) / Math.Max(1.0, work.Height), 0.02, 0.98);
        _view = ViewState.IdleCollapsed;
        _targetExpanded = false;
        FlyoutHost.Visibility = Visibility.Collapsed;
        var target = ComputeTargetRect(ViewState.IdleCollapsed);
        _suppressHoverUntil = Environment.TickCount + 650;
        PlacementChanged?.Invoke(this, EventArgs.Empty);
        StartBoundsAnimation(target, 170, () => { if (!_dragging) { _view = ViewState.IdleCollapsed; } });
    }

    private void BuildMenu()
    {
        AddMenuRow(IconKind.Crop, "区域截屏", DockAction.RegionScreenshot, Color.FromRgb(0x82, 0xBE, 0xFF));
        AddMenuRow(IconKind.Monitor, "全屏截屏", DockAction.FullScreenshot, Color.FromRgb(0x82, 0xBE, 0xFF));
        AddMenuRow(IconKind.Video, "区域录屏", DockAction.RegionRecord, Color.FromRgb(0xFF, 0x92, 0x97));
        AddMenuRow(IconKind.MonitorRecord, "全屏录屏", DockAction.FullRecord, Color.FromRgb(0xFF, 0x92, 0x97));
        AddMenuDivider();
        AddMenuRow(IconKind.Tune, "设置", DockAction.Settings, Color.FromRgb(0xAB, 0xBB, 0xD4));
        AddMenuRow(IconKind.Power, "退出边录", DockAction.Exit, Color.FromRgb(0xAB, 0xBB, 0xD4));
    }

    private void AddMenuRow(IconKind icon, string text, DockAction action, Color iconColor)
    {
        var button = new Button
        {
            Style = (Style)FindResource("DockRowStyle"),
            Height = 34,
            ToolTip = text,
        };
        AutomationProperties.SetName(button, text);
        var grid = new Grid { Margin = new Thickness(7, 0, 6, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(23) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var glyph = new IconGlyph
        {
            Kind = icon,
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(iconColor),
            StrokeThickness = 1.65,
        };
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0, 0, 0),
        };
        label.SetResourceReference(TextBlock.ForegroundProperty,
            action == DockAction.Exit ? "ThemeBrush_D9E3F5" : "ThemeBrush_F4F7FF");
        Grid.SetColumn(glyph, 0);
        Grid.SetColumn(label, 1);
        grid.Children.Add(glyph);
        grid.Children.Add(label);
        button.Content = grid;
        button.Click += (_, _) => HandleMenuClick(action);
        MenuStack.Children.Add(button);
    }

    private void AddMenuDivider()
    {
        var divider = new Border
        {
            Height = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 6, 0),
        };
        divider.SetResourceReference(Border.BackgroundProperty, "ThemeBrush_22FFFFFF");
        MenuStack.Children.Add(new Border
        {
            Height = 7,
            Margin = new Thickness(0),
            Child = divider,
        });
    }

    private void HandleMenuClick(DockAction action)
    {
        if (_view != ViewState.IdleCollapsed && _view != ViewState.IdleExpanded) return;
        CancelHover();
        SetExpanded(false, immediate: true);
        _suppressHoverUntil = Environment.TickCount + 500;
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() => ActionRequested?.Invoke(this, action)));
    }

    public void SetExpanded(bool expanded, bool immediate)
    {
        if (!_loaded)
        {
            _targetExpanded = expanded;
            return;
        }
        CancelHover();
        _targetExpanded = expanded;
        var targetView = expanded ? ViewState.IdleExpanded : ViewState.IdleCollapsed;
        var target = ComputeTargetRect(targetView);
        _view = targetView;

        if (immediate)
        {
            _animation = null;
            if (_animTimer != null) _animTimer.Stop();
            _animToken++;
            StopFlyoutAnimations();
            FlyoutHost.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            FlyoutHost.Opacity = expanded ? 1 : 0;
            FlyoutTranslate.X = 0;
            ApplyPhysicalRect(target);
            return;
        }

        double fromX = _side == DockSide.Right ? -10 : 10;
        if (expanded)
        {
            FlyoutHost.Visibility = Visibility.Visible;
            FlyoutHost.Opacity = 0;
            FlyoutTranslate.X = fromX;
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            FlyoutHost.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(160)) { EasingFunction = ease });
            FlyoutTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
        }
        else
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            FlyoutHost.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(100)) { EasingFunction = ease });
            FlyoutTranslate.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(_side == DockSide.Right ? -8 : 8, TimeSpan.FromMilliseconds(110)) { EasingFunction = ease });
        }
        StartBoundsAnimation(target, expanded ? 180 : 135, () =>
        {
            if (!_targetExpanded)
            {
                FlyoutHost.Visibility = Visibility.Collapsed;
                StopFlyoutAnimations();
                FlyoutHost.Opacity = 0;
                FlyoutTranslate.X = 0;
            }
        });
    }

    private void StopFlyoutAnimations()
    {
        FlyoutHost.BeginAnimation(OpacityProperty, null);
        FlyoutTranslate.BeginAnimation(TranslateTransform.XProperty, null);
    }

    public void CollapseInstant()
    {
        CancelHover();
        _suppressHoverUntil = Environment.TickCount + 450;
        SetExpanded(false, immediate: true);
    }

    internal void DebugShowFlyoutOnly()
    {
        CancelHover();
        _targetExpanded = true;
        _view = ViewState.IdleExpanded;
        StopFlyoutAnimations();
        FlyoutHost.Visibility = Visibility.Visible;
        FlyoutHost.Opacity = 1;
        FlyoutTranslate.X = 0;
    }

    internal void DebugResizeOnly()
    {
        CancelHover();
        var target = ComputeTargetRect(ViewState.IdleExpanded);
        ApplyPhysicalRect(target);
    }

    /// <summary>Hides the dock before a screenshot / region selection so it never appears in the pixels.</summary>
    public async System.Threading.Tasks.Task HideForCaptureAsync(int delayMs = 85)
    {
        CancelHover();
        SetExpanded(false, immediate: true);
        Visibility = Visibility.Hidden;
        await System.Threading.Tasks.Task.Delay(delayMs);
    }

    public void ShowAfterCapture()
    {
        Visibility = Visibility.Visible;
        _suppressHoverUntil = Environment.TickCount + 500;
        PlaceImmediate(ViewState.IdleCollapsed);
    }

    public void HideDock()
    {
        CancelHover();
        SetExpanded(false, immediate: true);
        Visibility = Visibility.Hidden;
    }

    public void ShowDock()
    {
        _suppressHoverUntil = Environment.TickCount + 550;
        Visibility = Visibility.Visible;
        if (_loaded)
            PlaceImmediate(_targetExpanded ? ViewState.IdleExpanded : ViewState.IdleCollapsed);
    }

    public void SetDockPlacement(DockSide side, double dockY)
    {
        CancelHover();
        _side = side;
        _dockY = Math.Clamp(dockY, 0.02, 0.98);
        if (!_loaded) return;
        PlaceImmediate(_targetExpanded ? ViewState.IdleExpanded : ViewState.IdleCollapsed);
    }

    public void RefreshPlacement()
    {
        if (!_loaded) return;
        PlaceImmediate(_targetExpanded ? ViewState.IdleExpanded : ViewState.IdleCollapsed);
    }

    /// <summary>
    /// Adjusts the translucency of the orb and fly-out surfaces while keeping icons and labels fully opaque.
    /// opacityFactor is 1.0 for fully solid and 0.35 for very translucent.
    /// </summary>
    public void SetSurfaceOpacity(double opacityFactor)
    {
        _surfaceOpacity = Math.Clamp(opacityFactor, 0.35, 1.0);
        ApplySurfaceOpacity();
    }

    /// <summary>Scales the floating orb without scaling the fly-out menu. 100 = standard 50 DIP orb.</summary>
    public void SetOrbSizePercent(int percent)
    {
        percent = Math.Clamp(percent, 70, 150);
        double size = BaseOrbSize * percent / 100.0;
        if (Math.Abs(size - _orbSize) < 0.01) return;
        CancelHover();
        _orbSize = size;
        OrbHost.LayoutTransform = new ScaleTransform(percent / 100.0, percent / 100.0);
        if (!_loaded) return;
        PlaceImmediate(_targetExpanded ? ViewState.IdleExpanded : ViewState.IdleCollapsed);
    }

    private void ApplySurfaceOpacity()
    {
        double f = _surfaceOpacity;
        OrbShadow.Opacity = f;
        OrbBody.Background = BuildOrbBrush(f);
        OrbBody.BorderBrush = new SolidColorBrush(Color.FromArgb(ScaleAlpha(0x72, f), 255, 255, 255));
        OrbGloss.Fill = new SolidColorBrush(Color.FromArgb(ScaleAlpha(0x1F, f), 255, 255, 255));
        FlyoutShadow.Opacity = f;
        FlyoutBody.Background = BuildPanelBrush(f);
        FlyoutBody.BorderBrush = ThemeManager.IsLight
            ? new SolidColorBrush(Color.FromArgb(ScaleAlpha(0x2B, f), 15, 29, 48))
            : new SolidColorBrush(Color.FromArgb(ScaleAlpha(0x2B, f), 255, 255, 255));
    }

    private static byte ScaleAlpha(int alpha, double factor) =>
        (byte)Math.Clamp((int)Math.Round(alpha * factor), 0, 255);

    private static LinearGradientBrush BuildOrbBrush(double factor)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(ScaleAlpha(0xFF, factor), 0x62, 0xA8, 0xFF), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(ScaleAlpha(0xFF, factor), 0x2E, 0x7D, 0xFF), 0.50));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(ScaleAlpha(0xFF, factor), 0x16, 0xC8, 0xD5), 1.0));
        brush.Freeze();
        return brush;
    }

    private static LinearGradientBrush BuildPanelBrush(double factor)
    {
        bool light = ThemeManager.IsLight;
        var top = light ? Color.FromRgb(255, 255, 255) : Color.FromRgb(0x18, 0x23, 0x37);
        var bottom = light ? Color.FromRgb(242, 246, 251) : Color.FromRgb(0x10, 0x19, 0x2A);
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 0.985) };
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(ScaleAlpha(0xFF, factor), top.R, top.G, top.B), 0.0));
        brush.GradientStops.Add(new GradientStop(Color.FromArgb(ScaleAlpha(0xFF, factor), bottom.R, bottom.G, bottom.B), 1.0));
        brush.Freeze();
        return brush;
    }

    private Rect ComputeTargetRect(ViewState state)
    {
        double scale = Native.GetScale(_hwnd);
        var (_, work) = Native.GetMonitorRectangles(_hwnd);
        double minVisibleGap = 4 * scale;
        double orbPx = _orbSize * scale, shadowPx = Shadow * scale;
        int winW, winH;
        if (state == ViewState.IdleExpanded)
        {
            winW = (int)Math.Round(ExpandedWidth * scale);
            winH = (int)Math.Round(ExpandedHeight * scale);
        }
        else
        {
            winW = (int)Math.Round(CollapsedWidth * scale);
            winH = (int)Math.Round(CollapsedHeight * scale);
        }

        double windowRight = work.Right - (EdgeGap - Shadow) * scale;
        double windowLeft = work.Left + (EdgeGap - Shadow) * scale;
        int left = _side == DockSide.Right
            ? (int)Math.Round(windowRight - winW)
            : (int)Math.Round(windowLeft);

        double orbTop = work.Top + _dockY * work.Height - orbPx / 2.0;
        double minOrbTop = work.Top + minVisibleGap;
        double maxOrbTop = work.Bottom - minVisibleGap - orbPx;
        if (maxOrbTop < minOrbTop) maxOrbTop = minOrbTop;
        orbTop = Math.Clamp(orbTop, minOrbTop, maxOrbTop);

        double top;
        if (state == ViewState.IdleExpanded)
        {
            double flyoutPx = FlyoutHeight * scale;
            double desired = orbTop - shadowPx;
            double maxTop = work.Bottom - minVisibleGap - flyoutPx - shadowPx;
            double minTop = work.Top + minVisibleGap - shadowPx;
            top = Math.Min(desired, Math.Max(minTop, maxTop));
            top = Math.Max(minTop, top);
        }
        else
        {
            top = orbTop - shadowPx;
        }
        return new Rect(left, Math.Round(top), winW, winH);
    }

    private void UpdateCanvasLayout(double widthDip)
    {
        Canvas.SetLeft(OrbHost, _side == DockSide.Right ? widthDip - Shadow - _orbSize : Shadow);
        Canvas.SetTop(OrbHost, Shadow);
        Canvas.SetLeft(FlyoutHost, _side == DockSide.Right ? Shadow : Shadow + _orbSize + FlyoutGap);
        Canvas.SetTop(FlyoutHost, Shadow);
    }

    private void ApplyPhysicalRect(Rect rect)
    {
        if (_hwnd == IntPtr.Zero) return;
        double scale = Native.GetScale(_hwnd);
        double wd = rect.Width / scale, hd = rect.Height / scale;
        Width = wd;
        Height = hd;
        UpdateCanvasLayout(wd);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, (int)Math.Round(rect.Left), (int)Math.Round(rect.Top),
            (int)Math.Round(rect.Width), (int)Math.Round(rect.Height), Native.SWP_NOACTIVATE);
    }

    private void PlaceImmediate(ViewState state)
    {
        if (_hwnd == IntPtr.Zero) return;
        _animation = null;
        if (_animTimer != null) _animTimer.Stop();
        _animToken++;
        ApplyPhysicalRect(ComputeTargetRect(state));
    }

    private void StartBoundsAnimation(Rect target, double durationMs, Action? completed)
    {
        if (_hwnd == IntPtr.Zero)
        {
            completed?.Invoke();
            return;
        }
        Native.GetWindowRect(_hwnd, out var r);
        Rect from = new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        _animToken++;
        int token = _animToken;
        if (from == target || durationMs <= 1)
        {
            ApplyPhysicalRect(target);
            completed?.Invoke();
            return;
        }
        _animation = new BoundsAnimation { Token = token, DurationMs = durationMs, From = from, To = target, Completed = completed };
        _animation.Clock.Restart();
        if (_animTimer == null)
        {
            _animTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(15) };
            _animTimer.Tick += AnimTimer_Tick;
        }
        _animTimer.Start();
    }

    private void AnimTimer_Tick(object? sender, EventArgs e)
    {
        var anim = _animation;
        if (anim == null)
        {
            _animTimer?.Stop();
            return;
        }
        double t = Math.Min(1.0, anim.Clock.Elapsed.TotalMilliseconds / anim.DurationMs);
        double ease = 1.0 - Math.Pow(1.0 - t, 3.0);
        double l = anim.From.Left + (anim.To.Left - anim.From.Left) * ease;
        double tp = anim.From.Top + (anim.To.Top - anim.From.Top) * ease;
        double w = anim.From.Width + (anim.To.Width - anim.From.Width) * ease;
        double h = anim.From.Height + (anim.To.Height - anim.From.Height) * ease;
        var r = new Rect(Math.Round(l), Math.Round(tp), Math.Max(1, Math.Round(w)), Math.Max(1, Math.Round(h)));
        if (t >= 1.0)
        {
            r = anim.To;
            ApplyPhysicalRect(r);
            _animation = null;
            _animTimer?.Stop();
            anim.Completed?.Invoke();
            return;
        }
        ApplyPhysicalRect(r);
    }
}
