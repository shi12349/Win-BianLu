using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace BianLu;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _working;
    private string _shotFolder = "";
    private string _videoFolder = "";
    private readonly Action<AppSettings>? _previewChanged;
    private bool _uiReady;
    public AppSettings? ResultSettings { get; private set; }
    public bool Saved { get; private set; }

    public SettingsWindow(AppSettings current, string recordModifier = "Alt", Action<AppSettings>? previewChanged = null)
    {
        ThemeManager.EnsureInitialized();
        InitializeComponent();
        ThemeManager.Register(this);
        _previewChanged = previewChanged;
        RecordModifierText.Text = string.IsNullOrWhiteSpace(recordModifier) ? "Alt" : recordModifier;
        _working = current.Clone();
        _working.Normalize();
        try
        {
            Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
        }
        catch { /* icon is optional */ }
        LoadFrom(_working);
        _uiReady = true;
        // Every control previews immediately. Only the Save button commits; Cancel restores the caller's
        // snapshot before this window is discarded.
        foreach (var radio in new[] { Fps30, Fps60, Fps90, Fps120, FpsUnlimited,
                     ResOriginal, Res720, Res1080, Res4K, AudioOff, AudioSystem, AudioMic, AudioBoth,
                     QualitySmooth, QualityStandard, QualityHigh, EncoderSmart, EncoderCpu, EncoderGpu,
                     Countdown0, Countdown3, Countdown5,
                     ThemeSystem, ThemeDark, ThemeLight,
                     DockLeft, DockRight })
            radio.Checked += SettingControl_Changed;
        foreach (var check in new[] { RecCursorSwitch, CopyShotSwitch, ShotCursorSwitch, StartupSwitch })
        {
            check.Checked += SettingControl_Changed;
            check.Unchecked += SettingControl_Changed;
        }
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Saved = false;
                Close();
                e.Handled = true;
            }
        };
        Loaded += (_, _) =>
        {
            Activate();
            Focus();
        };
    }

    private void LoadFrom(AppSettings s)
    {
        Fps30.IsChecked = s.Fps == 30;
        Fps60.IsChecked = s.Fps == 60;
        Fps90.IsChecked = s.Fps == 90;
        Fps120.IsChecked = s.Fps == 120;
        FpsUnlimited.IsChecked = s.Fps == 0;
        ResOriginal.IsChecked = s.ResolutionPreset == RecordingResolutionPreset.Original;
        Res720.IsChecked = s.ResolutionPreset == RecordingResolutionPreset.P720;
        Res1080.IsChecked = s.ResolutionPreset == RecordingResolutionPreset.P1080;
        Res4K.IsChecked = s.ResolutionPreset == RecordingResolutionPreset.Uhd4K;
        AudioOff.IsChecked = s.AudioMode == AudioCaptureMode.Off;
        AudioSystem.IsChecked = s.AudioMode == AudioCaptureMode.System;
        AudioMic.IsChecked = s.AudioMode == AudioCaptureMode.Microphone;
        AudioBoth.IsChecked = s.AudioMode == AudioCaptureMode.SystemAndMicrophone;
        QualitySmooth.IsChecked = s.Quality == 0;
        QualityStandard.IsChecked = s.Quality == 1;
        QualityHigh.IsChecked = s.Quality == 2;
        EncoderSmart.IsChecked = s.EncoderMode == VideoEncoderMode.Smart;
        EncoderCpu.IsChecked = s.EncoderMode == VideoEncoderMode.Cpu;
        EncoderGpu.IsChecked = s.EncoderMode == VideoEncoderMode.Gpu;
        ThemeSystem.IsChecked = s.Theme == AppTheme.System;
        ThemeDark.IsChecked = s.Theme == AppTheme.Dark;
        ThemeLight.IsChecked = s.Theme == AppTheme.Light;
        Countdown0.IsChecked = s.CountdownSeconds == 0;
        Countdown3.IsChecked = s.CountdownSeconds == 3;
        Countdown5.IsChecked = s.CountdownSeconds == 5;
        RecCursorSwitch.IsChecked = s.RecordingIncludeCursor;
        CopyShotSwitch.IsChecked = s.CopyScreenshotToClipboard;
        ShotCursorSwitch.IsChecked = s.ScreenshotIncludeCursor;
        DockLeft.IsChecked = s.DockEdge == DockSide.Left;
        DockRight.IsChecked = s.DockEdge == DockSide.Right;
        StartupSwitch.IsChecked = s.LaunchOnStartup;
        OpacitySlider.Value = Math.Clamp(Math.Round((1.0 - s.SurfaceOpacity) * 100.0), OpacitySlider.Minimum, OpacitySlider.Maximum);
        if (OpacityValueText != null) OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value)}%";
        SizeSlider.Value = Math.Clamp(s.OrbSizePercent, (int)SizeSlider.Minimum, (int)SizeSlider.Maximum);
        if (SizeValueText != null) SizeValueText.Text = $"{(int)Math.Round(SizeSlider.Value)}%";
        _shotFolder = s.EffectiveScreenshotFolder;
        _videoFolder = s.EffectiveVideoFolder;
        SetFolderText(ShotPathText, _shotFolder);
        SetFolderText(VideoPathText, _videoFolder);
    }

    private static void SetFolderText(System.Windows.Controls.TextBlock target, string path)
    {
        target.Text = CompactPath(path);
        target.ToolTip = path;
    }

    private static string CompactPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string trimmed = path.TrimEnd('\\', '/');
        if (trimmed.Length <= 30) return trimmed;
        var parts = trimmed.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2) return "…\\" + parts[^2] + "\\" + parts[^1];
        return "…" + trimmed[^28..];
    }

    private AppSettings ReadFromControls()
    {
        var s = _working.Clone();
        s.Fps = FpsUnlimited.IsChecked == true ? 0 : Fps120.IsChecked == true ? 120 : Fps90.IsChecked == true ? 90 : Fps60.IsChecked == true ? 60 : 30;
        s.ResolutionPreset = Res720.IsChecked == true ? RecordingResolutionPreset.P720
            : Res1080.IsChecked == true ? RecordingResolutionPreset.P1080
            : Res4K.IsChecked == true ? RecordingResolutionPreset.Uhd4K
            : RecordingResolutionPreset.Original;
        s.AudioMode = AudioSystem.IsChecked == true ? AudioCaptureMode.System
            : AudioMic.IsChecked == true ? AudioCaptureMode.Microphone
            : AudioBoth.IsChecked == true ? AudioCaptureMode.SystemAndMicrophone
            : AudioCaptureMode.Off;
        s.Quality = QualitySmooth.IsChecked == true ? 0 : QualityStandard.IsChecked == true ? 1 : 2;
        s.EncoderMode = EncoderGpu.IsChecked == true ? VideoEncoderMode.Gpu
            : EncoderCpu.IsChecked == true ? VideoEncoderMode.Cpu
            : VideoEncoderMode.Smart;
        s.Theme = ThemeLight.IsChecked == true ? AppTheme.Light
            : ThemeDark.IsChecked == true ? AppTheme.Dark
            : AppTheme.System;
        s.CountdownSeconds = Countdown0.IsChecked == true ? 0 : Countdown5.IsChecked == true ? 5 : 3;
        s.RecordingIncludeCursor = RecCursorSwitch.IsChecked == true;
        s.CopyScreenshotToClipboard = CopyShotSwitch.IsChecked == true;
        s.ScreenshotIncludeCursor = ShotCursorSwitch.IsChecked == true;
        s.DockEdge = DockLeft.IsChecked == true ? DockSide.Left : DockSide.Right;
        s.LaunchOnStartup = StartupSwitch.IsChecked == true;
        s.SurfaceOpacity = OpacityFromSlider();
        s.OrbSizePercent = (int)Math.Round(SizeSlider.Value);
        s.ScreenshotFolder = _shotFolder.Trim();
        s.VideoFolder = _videoFolder.Trim();
        s.Normalize();
        return s;
    }

    private double OpacityFromSlider() => Math.Clamp(1.0 - OpacitySlider.Value / 100.0, 0.35, 1.0);

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityValueText == null || OpacitySlider == null) return;
        OpacityValueText.Text = $"{(int)Math.Round(OpacitySlider.Value)}%";
        NotifyPreviewChanged();
    }

    private void SizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (SizeValueText == null || SizeSlider == null) return;
        SizeValueText.Text = $"{(int)Math.Round(SizeSlider.Value)}%";
        NotifyPreviewChanged();
    }

    private void SettingControl_Changed(object sender, RoutedEventArgs e)
    {
        NotifyPreviewChanged();
    }

    private void NotifyPreviewChanged()
    {
        if (!_uiReady || _previewChanged == null) return;
        _previewChanged(ReadFromControls());
    }

    private void HeaderDrag_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) { /* ignore */ }
    }

    private void ChooseShotButton_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("选择截图保存文件夹", _shotFolder);
        if (path != null)
        {
            _shotFolder = path;
            SetFolderText(ShotPathText, path);
            NotifyPreviewChanged();
        }
    }

    private void ChooseVideoButton_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder("选择录屏保存文件夹", _videoFolder);
        if (path != null)
        {
            _videoFolder = path;
            SetFolderText(VideoPathText, path);
            NotifyPreviewChanged();
        }
    }

    private string? PickFolder(string title, string current)
    {
        try
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = title,
                Multiselect = false,
            };
            try
            {
                if (!string.IsNullOrWhiteSpace(current) && Directory.Exists(current))
                    dialog.InitialDirectory = current;
                else
                {
                    var parent = Path.GetDirectoryName(current);
                    if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent)) dialog.InitialDirectory = parent;
                }
            }
            catch { /* ignore invalid initial directory */ }
            return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
        }
        catch (Exception ex)
        {
            Log.Error("选择文件夹失败", ex);
            MessageBox.Show(this, "无法打开文件夹选择器：" + ex.Message, "边录", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var s = ReadFromControls();
        if (string.IsNullOrWhiteSpace(s.ScreenshotFolder) || string.IsNullOrWhiteSpace(s.VideoFolder))
        {
            MessageBox.Show(this, "请先选择截图和录屏的保存文件夹。", "边录", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string shotFolder = s.ScreenshotFolder;
        if (!EnsureWritableOrOfferFallback(ref shotFolder, ShotPathText, "截图", video: false)) return;
        s.ScreenshotFolder = shotFolder;
        _shotFolder = shotFolder;
        string videoFolder = s.VideoFolder;
        if (!EnsureWritableOrOfferFallback(ref videoFolder, VideoPathText, "录屏", video: true)) return;
        s.VideoFolder = videoFolder;
        _videoFolder = videoFolder;
        ResultSettings = s;
        Saved = true;
        try { DialogResult = true; } catch (InvalidOperationException) { Close(); }
    }

    private bool EnsureWritableOrOfferFallback(ref string folder, System.Windows.Controls.TextBlock target, string label, bool video)
    {
        if (FolderWriteCheck.CanWrite(folder, out string error)) return true;
        string fallback = FolderWriteCheck.FallbackFolder(video);
        string message = FolderWriteCheck.Explain(label, folder, error) +
                         "\n\n是否改用边录自己的数据目录（可随时在设置中更改）？\n" + fallback;
        var answer = MessageBox.Show(this, message, "边录 · 保存位置不可写", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return false;
        if (FolderWriteCheck.CanWrite(fallback, out string fallbackError))
        {
            folder = fallback;
            SetFolderText(target, fallback);
            return true;
        }
        MessageBox.Show(this, "备用位置同样无法写入：\n" + fallback + "\n\n" + fallbackError +
                              "\n\n请检查磁盘空间、文件夹权限或安全软件设置。", "边录 · 保存位置不可写",
            MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        Saved = false;
        try { DialogResult = false; } catch (InvalidOperationException) { Close(); }
    }
}
