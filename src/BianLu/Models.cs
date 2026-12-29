using System;
using System.Drawing;
using System.IO;
using System.Text.Json.Serialization;

namespace BianLu;

public enum DockSide
{
    Left = 0,
    Right = 1,
}

public enum DockAction
{
    RegionScreenshot,
    FullScreenshot,
    RegionRecord,
    FullRecord,
    Settings,
    Exit,
    TogglePause,
    StopRecording,
}

public enum RecordingResolutionPreset
{
    Original = 0,
    P720 = 1,
    P1080 = 2,
    Uhd4K = 3,
}

public enum AudioCaptureMode
{
    Off = 0,
    System = 1,
    Microphone = 2,
    SystemAndMicrophone = 3,
}

public enum VideoEncoderMode
{
    Smart = 0,
    Cpu = 1,
    Gpu = 2,
}

public enum AppTheme
{
    System = 0,
    Dark = 1,
    Light = 2,
}

public static class RecordingResolution
{
    /// <summary>Returns the even output size for a preset, fitting within 1280x720 / 1920x1080 / 3840x2160.</summary>
    public static Size OutputSize(Size source, RecordingResolutionPreset preset)
    {
        int sw = Math.Max(16, source.Width), sh = Math.Max(16, source.Height);
        (int maxW, int maxH) = preset switch
        {
            RecordingResolutionPreset.P720 => (1280, 720),
            RecordingResolutionPreset.P1080 => (1920, 1080),
            RecordingResolutionPreset.Uhd4K => (3840, 2160),
            _ => (sw, sh),
        };
        double scale = Math.Min(maxW / (double)sw, maxH / (double)sh);
        int w = Math.Max(16, (int)Math.Round(sw * scale));
        int h = Math.Max(16, (int)Math.Round(sh * scale));
        w &= ~1;
        h &= ~1;
        return new Size(Math.Max(16, w), Math.Max(16, h));
    }

    public static string DisplayName(RecordingResolutionPreset preset) => preset switch
    {
        RecordingResolutionPreset.P720 => "720P",
        RecordingResolutionPreset.P1080 => "1080P",
        RecordingResolutionPreset.Uhd4K => "4K",
        _ => "原始",
    };
}

public sealed class AppSettings
{
    /// <summary>0 = unlimited (as fast as the machine can capture/encode), else 30/60/90/120.</summary>
    public int Fps { get; set; } = 30;
    /// <summary>0 = instant, otherwise seconds.</summary>
    public int CountdownSeconds { get; set; } = 3;
    /// <summary>0 = 流畅, 1 = 标准, 2 = 高清.</summary>
    public int Quality { get; set; } = 2;
    public RecordingResolutionPreset ResolutionPreset { get; set; } = RecordingResolutionPreset.Original;
    public AudioCaptureMode AudioMode { get; set; } = AudioCaptureMode.System;
    public VideoEncoderMode EncoderMode { get; set; } = VideoEncoderMode.Smart;
    public bool ScreenshotIncludeCursor { get; set; } = false;
    public bool RecordingIncludeCursor { get; set; } = true;
    public bool CopyScreenshotToClipboard { get; set; } = true;
    public DockSide DockEdge { get; set; } = DockSide.Right;
    /// <summary>Normalized vertical position (0..1) of the orb's centre inside the monitor work area.</summary>
    public double DockY { get; set; } = 0.5;
    public string ScreenshotFolder { get; set; } = "";
    public string VideoFolder { get; set; } = "";
    public bool LaunchOnStartup { get; set; } = false;
    /// <summary>Opacity of the idle floating orb and fly-out surfaces (0.35 = very translucent, 1.0 = solid).</summary>
    public double SurfaceOpacity { get; set; } = 0.92;
    /// <summary>Size of the floating orb/tool window, as a percentage of the standard 50 DIP orb.</summary>
    public int OrbSizePercent { get; set; } = 100;
    /// <summary>Dark (original), Light, or follow the Windows app theme.</summary>
    public AppTheme Theme { get; set; } = AppTheme.System;

    [JsonIgnore]
    public string EffectiveScreenshotFolder => string.IsNullOrWhiteSpace(ScreenshotFolder) ? AppPaths.DefaultScreenshotFolder : ScreenshotFolder;
    [JsonIgnore]
    public string EffectiveVideoFolder => string.IsNullOrWhiteSpace(VideoFolder) ? AppPaths.DefaultVideoFolder : VideoFolder;

    public AppSettings Clone() => (AppSettings)MemberwiseClone();

    public void Normalize()
    {
        if (Fps != 0 && Fps != 30 && Fps != 60 && Fps != 90 && Fps != 120) Fps = 30;
        if (CountdownSeconds != 0 && CountdownSeconds != 3 && CountdownSeconds != 5) CountdownSeconds = 3;
        if (Quality < 0 || Quality > 2) Quality = 2;
        if (!Enum.IsDefined(typeof(RecordingResolutionPreset), ResolutionPreset)) ResolutionPreset = RecordingResolutionPreset.Original;
        if (!Enum.IsDefined(typeof(AudioCaptureMode), AudioMode)) AudioMode = AudioCaptureMode.System;
        if (!Enum.IsDefined(typeof(VideoEncoderMode), EncoderMode)) EncoderMode = VideoEncoderMode.Smart;
        if (!Enum.IsDefined(typeof(DockSide), DockEdge)) DockEdge = DockSide.Right;
        if (double.IsNaN(DockY) || double.IsInfinity(DockY)) DockY = 0.5;
        DockY = Math.Clamp(DockY, 0.02, 0.98);
        if (double.IsNaN(SurfaceOpacity) || double.IsInfinity(SurfaceOpacity)) SurfaceOpacity = 0.92;
        SurfaceOpacity = Math.Clamp(SurfaceOpacity, 0.35, 1.0);
        if (OrbSizePercent < 70) OrbSizePercent = 70;
        if (OrbSizePercent > 150) OrbSizePercent = 150;
        if (!Enum.IsDefined(typeof(AppTheme), Theme)) Theme = AppTheme.System;
        if (ScreenshotFolder == null) ScreenshotFolder = "";
        if (VideoFolder == null) VideoFolder = "";
    }
}

public sealed class RecordingCompletedEventArgs : EventArgs
{
    public bool Success { get; init; }
    public string OutputPath { get; init; } = "";
    public string? Error { get; init; }
    public TimeSpan Duration { get; init; }
    public long FramesWritten { get; init; }
    public double EffectiveFps { get; init; }
    public int OutputWidth { get; init; }
    public int OutputHeight { get; init; }
    public int RequestedFps { get; init; }
    public bool AudioRecorded { get; init; }
    public string AudioSourceSummary { get; init; } = "";
    public string EncoderBackend { get; init; } = "";
}

public enum ToastKind
{
    Success,
    Info,
    Error,
    Recording,
}
