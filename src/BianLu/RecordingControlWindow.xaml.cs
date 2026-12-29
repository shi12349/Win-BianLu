using System;
using System.Drawing;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace BianLu;

/// <summary>
/// Opaque, non-layered recording control pill. It is intentionally NOT per-pixel transparent: Windows only
/// allows SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) on non-layered windows, which is what keeps the
/// control out of every captured video frame while it stays visible on the real screen.
/// </summary>
public partial class RecordingControlWindow : Window
{
    public event EventHandler<DockAction>? ActionRequested;

    private IntPtr _hwnd;
    private HwndSource? _source;
    private DockSide _side = DockSide.Right;
    private double _dockY = 0.5;
    private Rectangle _workArea;
    private double _scale = 1.0;
    private bool _paused;
    private bool _saving;
    private bool _captureExcluded;
    private bool _closed;

    public RecordingControlWindow()
    {
        ThemeManager.EnsureInitialized();
        InitializeComponent();
        ThemeManager.Register(this);
        if (AppRuntime.CuaDebug)
        {
            ShowInTaskbar = true;
            ShowActivated = true;
        }
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => { PositionWindow(); ApplyRoundRegion(); };
        Closed += (_, _) => _closed = true;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _source?.AddHook(WndProc);
        long style = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        if (AppRuntime.CuaDebug)
        {
            style &= ~(long)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            style |= Native.WS_EX_APPWINDOW;
        }
        else
        {
            style |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
            style &= ~Native.WS_EX_APPWINDOW;
        }
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(style));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE && !AppRuntime.CuaDebug)
        {
            handled = true;
            return new IntPtr(Native.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    public void ShowOnEdge(DockSide side, double dockY, Rectangle workArea, double scale, string meta)
    {
        _side = side;
        _dockY = Math.Clamp(dockY, 0.02, 0.98);
        _workArea = workArea;
        _scale = scale > 0.1 ? scale : 1.0;
        RecMeta.Text = meta;
        RecMeta.FontSize = meta.Length > 14 ? 7.5 : 8.5;
        UpdateRecordingUi(TimeSpan.Zero, false);
        PauseButton.IsEnabled = true;
        StopButton.IsEnabled = true;
        _saving = false;
        if (!IsVisible) Show();
        UpdateLayout();
        PositionWindow();
        ApplyRoundRegion();
        SetCaptureExclusion(true);
        StartPulse();
    }

    public void PositionWindow()
    {
        if (_hwnd == IntPtr.Zero || _workArea.Width <= 0) return;
        double s = _scale;
        int w = (int)Math.Round(76 * s);
        int h = (int)Math.Round(140 * s);
        int edgeGap = (int)Math.Round(8 * s);
        int left = _side == DockSide.Right ? _workArea.Right - edgeGap - w : _workArea.Left + edgeGap;
        int minTop = _workArea.Top + (int)Math.Round(4 * s);
        int maxTop = Math.Max(minTop, _workArea.Bottom - (int)Math.Round(4 * s) - h);
        int desiredTop = (int)Math.Round(_workArea.Top + _dockY * _workArea.Height - h / 2.0);
        int top = Math.Clamp(desiredTop, minTop, maxTop);
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, left, top, w, h,
            Native.SWP_NOACTIVATE);
    }

    private void ApplyRoundRegion()
    {
        if (_hwnd == IntPtr.Zero || !Native.GetWindowRect(_hwnd, out var r)) return;
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return;
        int d = (int)Math.Round(22 * 2 * _scale);
        IntPtr region = CreateRoundRectRgn(0, 0, w + 1, h + 1, d, d);
        if (region != IntPtr.Zero)
        {
            // SetWindowRgn takes ownership of the region on success.
            if (SetWindowRgn(_hwnd, region, true) == 0) DeleteObject(region);
        }
    }

    public bool SetCaptureExclusion(bool exclude)
    {
        if (_hwnd == IntPtr.Zero) return false;
        bool ok = Native.SetWindowDisplayAffinity(_hwnd, exclude ? Native.WDA_EXCLUDEFROMCAPTURE : Native.WDA_NONE);
        if (ok) _captureExcluded = exclude;
        else Log.Warn($"录屏控件 SetWindowDisplayAffinity({exclude}) 失败，Win32 错误 {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        return ok;
    }

    public bool IsCaptureExcluded => _captureExcluded;

    public void SetVisibleForTray(bool visible)
    {
        if (_closed) return;
        if (visible)
        {
            Visibility = Visibility.Visible;
            PositionWindow();
            ApplyRoundRegion();
            SetCaptureExclusion(true);
            if (!_paused && !_saving) StartPulse();
        }
        else
        {
            Visibility = Visibility.Hidden;
        }
    }

    public void UpdateRecordingUi(TimeSpan elapsed, bool paused)
    {
        if (_saving) return;
        _paused = paused;
        if (elapsed.TotalHours >= 1)
        {
            RecTimer.FontSize = 16;
            RecTimer.Text = $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }
        else
        {
            RecTimer.FontSize = 20;
            RecTimer.Text = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}";
        }
        if (paused)
        {
            RecTitle.Text = "已暂停";
            RecTitle.Foreground = new SolidColorBrush(ThemeManager.IsLight
                ? System.Windows.Media.Color.FromRgb(0x9A, 0x60, 0x00)
                : System.Windows.Media.Color.FromRgb(0xFF, 0xD3, 0x8A));
            RecDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF2, 0xB4, 0x54));
            RecDotHalo.Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x38, 0xF2, 0xB4, 0x54));
            PauseIcon.Kind = IconKind.Play;
            PauseButton.ToolTip = "继续录制";
        }
        else
        {
            RecTitle.Text = "录制中";
            RecTitle.Foreground = new SolidColorBrush(ThemeManager.IsLight
                ? System.Windows.Media.Color.FromRgb(0xC2, 0x2F, 0x3F)
                : System.Windows.Media.Color.FromRgb(0xFF, 0xB6, 0xBC));
            RecDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x72, 0x79));
            RecDotHalo.Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x40, 0xFF, 0x67, 0x6F));
            PauseIcon.Kind = IconKind.Pause;
            PauseButton.ToolTip = "暂停录制";
        }
    }

    public void ShowSavingState()
    {
        if (_saving) return;
        _saving = true;
        StopPulse();
        RecTitle.Text = "正在保存";
        RecTitle.Foreground = new SolidColorBrush(ThemeManager.IsLight
            ? System.Windows.Media.Color.FromRgb(0x16, 0x63, 0xB5)
            : System.Windows.Media.Color.FromRgb(0xA8, 0xDB, 0xFF));
        RecDot.Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6A, 0xD6, 0xFF));
        RecDotHalo.Fill = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x36, 0x6A, 0xD6, 0xFF));
        RecDotHalo.Opacity = 1;
        RecMeta.Text = "正在生成视频…";
        PauseButton.IsEnabled = false;
        StopButton.IsEnabled = false;
    }

    private void StartPulse()
    {
        var anim = new DoubleAnimation(1.0, 0.12, TimeSpan.FromMilliseconds(780))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        RecDotHalo.BeginAnimation(OpacityProperty, anim);
    }

    private void StopPulse()
    {
        RecDotHalo.BeginAnimation(OpacityProperty, null);
        RecDotHalo.Opacity = 1;
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || _closed) return;
        ActionRequested?.Invoke(this, DockAction.TogglePause);
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        if (_saving || _closed) return;
        ActionRequested?.Invoke(this, DockAction.StopRecording);
    }

    public void CloseControl()
    {
        if (_closed) return;
        try { StopPulse(); } catch { }
        try { SetCaptureExclusion(false); } catch { }
        try { Close(); } catch { }
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

}
