using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using RectD = System.Drawing.Rectangle;

namespace BianLu;

public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _lifeTimer;
    private int _showToken;
    private IntPtr _hwnd;
    private double _remainingMs;
    private double _totalMs = 5200;
    private Action? _primaryAction;
    private Action? _secondaryAction;
    private RectD _anchorWork;
    private bool _repositionQueued;

    public ToastWindow()
    {
        ThemeManager.EnsureInitialized();
        InitializeComponent();
        ThemeManager.Register(this);
        _lifeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
        _lifeTimer.Tick += LifeTimer_Tick;
        LifeTrack.SizeChanged += (_, _) => UpdateLifeBar();
        SizeChanged += (_, _) => Reposition();
        SourceInitialized += Toast_SourceInitialized;
        Root_Loaded();
    }

    private void Root_Loaded()
    {
        Loaded += (_, _) => Reposition();
    }

    private void Toast_SourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        var source = HwndSource.FromHwnd(_hwnd);
        source?.AddHook(ToastWndProc);
        if (AppRuntime.CuaDebug)
        {
            long dbgStyle = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            dbgStyle &= ~(long)(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE);
            dbgStyle |= Native.WS_EX_APPWINDOW;
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(dbgStyle));
            return;
        }
        long style = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
        style |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        style &= ~Native.WS_EX_APPWINDOW;
        Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(style));
    }

    private IntPtr ToastWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Native.WM_MOUSEACTIVATE && !AppRuntime.CuaDebug)
        {
            handled = true;
            return new IntPtr(Native.MA_NOACTIVATE);
        }
        return IntPtr.Zero;
    }

    public void ShowToast(
        ToastKind kind,
        string title,
        string subtitle,
        string? primaryLabel,
        Action? primaryAction,
        string? secondaryLabel,
        Action? secondaryAction,
        string? previewPath,
        RectD anchorWorkArea,
        int durationMs = 5200)
    {
        _anchorWork = anchorWorkArea;
        _primaryAction = primaryAction;
        _secondaryAction = secondaryAction;
        _totalMs = Math.Max(1800, durationMs);
        _remainingMs = _totalMs;

        TitleText.Text = title;
        SubtitleText.Text = subtitle;
        SubtitleText.ToolTip = subtitle;

        Color c1, c2;
        Color bar;
        IconKind icon;
        switch (kind)
        {
            case ToastKind.Recording:
                c1 = Color.FromRgb(0xFF, 0x7E, 0x85); c2 = Color.FromRgb(0xF0, 0x55, 0x60); bar = Color.FromRgb(0xFF, 0x7A, 0x82); icon = IconKind.Video;
                break;
            case ToastKind.Error:
                c1 = Color.FromRgb(0xE9, 0x6B, 0x72); c2 = Color.FromRgb(0xC2, 0x44, 0x50); bar = Color.FromRgb(0xFF, 0x72, 0x79); icon = IconKind.Close;
                break;
            case ToastKind.Info:
                c1 = Color.FromRgb(0x48, 0x94, 0xFF); c2 = Color.FromRgb(0x27, 0xBD, 0xD9); bar = Color.FromRgb(0x64, 0xAD, 0xFF); icon = IconKind.Check;
                break;
            default:
                c1 = Color.FromRgb(0x56, 0x9F, 0xFF); c2 = Color.FromRgb(0x22, 0xC7, 0xD3); bar = Color.FromRgb(0x6A, 0xAD, 0xFF); icon = IconKind.Crop;
                break;
        }
        var gradient = new LinearGradientBrush(c1, c2, 45);
        gradient.Freeze();
        IconBadge.Background = gradient;
        ToastIcon.Kind = icon;
        LifeBar.Background = new SolidColorBrush(bar);

        bool hasPrimary = !string.IsNullOrWhiteSpace(primaryLabel);
        bool hasSecondary = !string.IsNullOrWhiteSpace(secondaryLabel);
        PrimaryButton.Content = primaryLabel ?? "";
        SecondaryButton.Content = secondaryLabel ?? "";
        PrimaryButton.Visibility = hasPrimary ? Visibility.Visible : Visibility.Collapsed;
        SecondaryButton.Visibility = hasSecondary ? Visibility.Visible : Visibility.Collapsed;
        ButtonRow.Visibility = hasPrimary || hasSecondary ? Visibility.Visible : Visibility.Collapsed;

        BitmapImage? preview = null;
        if (!string.IsNullOrWhiteSpace(previewPath) && File.Exists(previewPath))
        {
            try
            {
                preview = new BitmapImage();
                preview.BeginInit();
                preview.CacheOption = BitmapCacheOption.OnLoad;
                preview.DecodePixelWidth = 680;
                preview.UriSource = new Uri(previewPath, UriKind.Absolute);
                preview.EndInit();
                preview.Freeze();
            }
            catch
            {
                preview = null;
            }
        }
        PreviewImage.Source = preview;
        PreviewHost.Visibility = preview != null ? Visibility.Visible : Visibility.Collapsed;

        _showToken++;
        _lifeTimer.Stop();
        BeginAnimation(OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        UpdateLayout();
        if (!IsVisible) Show();
        Opacity = 0;
        SlideTransform.Y = 14;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(230)) { EasingFunction = ease });
        Visibility = Visibility.Visible;
        UpdateLayout();
        Reposition();
        UpdateLifeBar();
        _lifeTimer.Start();
        QueueReposition();
    }

    private void QueueReposition()
    {
        if (_repositionQueued) return;
        _repositionQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _repositionQueued = false;
            UpdateLayout();
            Reposition();
            UpdateLifeBar();
        }));
    }

    private void Reposition()
    {
        if (_hwnd == IntPtr.Zero || !IsVisible) return;
        double scale = Native.GetScale(_hwnd);
        int w = (int)Math.Round(ActualWidth * scale);
        int h = (int)Math.Round(ActualHeight * scale);
        if (w <= 0 || h <= 0) return;
        var work = _anchorWork.Width > 0 ? _anchorWork : Native.GetMonitorRectangles(_hwnd).Work;
        int gap = (int)Math.Round(18 * scale);
        int x = work.Right - gap - w;
        int y = work.Bottom - gap - h;
        x = Math.Clamp(x, work.Left + 4, Math.Max(work.Left + 4, work.Right - w - 4));
        y = Math.Clamp(y, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - h - 4));
        Native.SetWindowPos(_hwnd, Native.HWND_TOPMOST, x, y, 0, 0,
            Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    private void LifeTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible) return;
        if (!IsMouseOver) _remainingMs -= 50;
        UpdateLifeBar();
        if (_remainingMs <= 0) Dismiss();
    }

    private void UpdateLifeBar()
    {
        double fraction = Math.Clamp(_remainingMs / _totalMs, 0, 1);
        LifeBar.Width = Math.Max(0, LifeTrack.ActualWidth * fraction);
    }

    public void Dismiss()
    {
        _lifeTimer.Stop();
        if (!IsVisible) return;
        int token = ++_showToken;
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(140))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            if (token != _showToken) return;
            Visibility = Visibility.Hidden;
            BeginAnimation(OpacityProperty, null);
            Opacity = 1;
        };
        BeginAnimation(OpacityProperty, fade);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 10, TimeSpan.FromMilliseconds(150)));
    }

    /// <summary>Hides the toast without animation so it can never leak into a screenshot.</summary>
    public void HideImmediately()
    {
        _lifeTimer.Stop();
        _showToken++;
        BeginAnimation(OpacityProperty, null);
        SlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
        Visibility = Visibility.Hidden;
        Opacity = 1;
        SlideTransform.Y = 14;
        _remainingMs = 0;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Dismiss();

    private void PrimaryButton_Click(object sender, RoutedEventArgs e)
    {
        var action = _primaryAction;
        Dismiss();
        if (action != null) Dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
    }

    private void SecondaryButton_Click(object sender, RoutedEventArgs e)
    {
        var action = _secondaryAction;
        Dismiss();
        if (action != null) Dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
    }
}
