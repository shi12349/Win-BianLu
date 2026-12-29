using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using RectD = System.Drawing.Rectangle;

namespace BianLu;

public partial class CountdownWindow : Window
{
    private RectD _anchor = RectD.Empty;
    private IntPtr _hwnd;

    public CountdownWindow()
    {
        ThemeManager.EnsureInitialized();
        InitializeComponent();
        ThemeManager.Register(this);
        SourceInitialized += OnSourceInitialized;
        Loaded += (_, _) => Reposition();
        SizeChanged += (_, _) => Reposition();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(WndProc);
        long style = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        style |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        style &= ~Native.WS_EX_APPWINDOW;
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(style));
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE)
        {
            handled = true;
            return new IntPtr(Native.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    /// <summary>Shows a non-interactive countdown overlay and returns after the final tick.</summary>
    public async Task RunAsync(int seconds, RectD targetRect, string targetLabel, string metaLabel)
    {
        if (seconds <= 0) return;
        _anchor = targetRect;
        TargetText.Text = $"{targetLabel} · {metaLabel}";
        Visibility = Visibility.Visible;
        UpdateLayout();
        Reposition();
        for (int n = seconds; n >= 1; n--)
        {
            NumberText.Text = n.ToString();
            NumberText.Opacity = 0;
            NumberText.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            var ringAnim = new DoubleAnimation(1, 0, TimeSpan.FromSeconds(1.0))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut },
            };
            Ring.BeginAnimation(RingProgress.ValueProperty, ringAnim);
            await Task.Delay(1000);
        }
        Hide();
    }

    private void Reposition()
    {
        if (_hwnd == IntPtr.Zero || _anchor.Width <= 0) return;
        UpdateLayout();
        double scale = Native.GetScale(_hwnd);
        int w = (int)Math.Round(ActualWidth * scale);
        int h = (int)Math.Round(ActualHeight * scale);
        if (w <= 0 || h <= 0) return;
        var (monitor, work) = Native.GetMonitorRectanglesFromRectangle(_anchor);
        int cx = _anchor.Left + _anchor.Width / 2;
        int cy = _anchor.Top + _anchor.Height / 2;
        int x = cx - w / 2;
        int y = cy - h / 2;
        int gap = (int)Math.Round(12 * scale);
        x = Math.Clamp(x, monitor.Left + gap, Math.Max(monitor.Left + gap, monitor.Right - w - gap));
        y = Math.Clamp(y, monitor.Top + gap, Math.Max(monitor.Top + gap, monitor.Bottom - h - gap));
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }
}
