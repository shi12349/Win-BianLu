using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace BianLu;

/// <summary>Off-screen settings-window render used for documentation and layout checks (--render-settings).</summary>
public static class PreviewRenderer
{
    public static async Task RenderSettingsAsync(string outputPath)
    {
        var settings = new AppSettings
        {
            Fps = 60,
            ResolutionPreset = RecordingResolutionPreset.P1080,
            AudioMode = AudioCaptureMode.System,
            Quality = 2,
            CountdownSeconds = 3,
            RecordingIncludeCursor = true,
            CopyScreenshotToClipboard = true,
            ScreenshotIncludeCursor = false,
            DockEdge = DockSide.Right,
            SurfaceOpacity = 0.92,
            ScreenshotFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "边录", "截图"),
            VideoFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "边录", "录屏"),
        };
        string previewTheme = Environment.GetEnvironmentVariable("BIANLU_PREVIEW_THEME") ?? "";
        if (previewTheme.Equals("light", StringComparison.OrdinalIgnoreCase)) settings.Theme = AppTheme.Light;
        else if (previewTheme.Equals("dark", StringComparison.OrdinalIgnoreCase)) settings.Theme = AppTheme.Dark;
        ThemeManager.Initialize(settings.Theme);
        var window = new SettingsWindow(settings, "Shift", null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -20000,
            Top = -20000,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        window.Show();
        window.UpdateLayout();
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(250);
        window.UpdateLayout();

        var root = (FrameworkElement)window.Content;
        // Grid.ActualWidth excludes its Margin, while RenderTargetBitmap includes the margin offset.
        int w = Math.Max(1, (int)Math.Round(root.ActualWidth + root.Margin.Left + root.Margin.Right));
        int h = Math.Max(1, (int)Math.Round(root.ActualHeight + root.Margin.Top + root.Margin.Bottom));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        string full = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using (var fs = File.Create(full)) encoder.Save(fs);
        window.Close();
    }
}
