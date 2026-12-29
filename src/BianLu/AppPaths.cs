using System;
using System.IO;

namespace BianLu;

/// <summary>Well-known locations used by the app. Supports a portable mode via a "portable.flag" file next to the exe.</summary>
public static class AppPaths
{
    private static bool _initialized;
    private static bool _portable;
    private static string _dataDir = "";
    private static string _logDir = "";
    private static string _defaultShots = "";
    private static string _defaultVideos = "";

    public static string DataDir { get { EnsureInit(); return _dataDir; } }
    public static string LogDir { get { EnsureInit(); return _logDir; } }
    public static string DefaultScreenshotFolder { get { EnsureInit(); return _defaultShots; } }
    public static string DefaultVideoFolder { get { EnsureInit(); return _defaultVideos; } }
    public static bool Portable { get { EnsureInit(); return _portable; } }

    public static string SettingsFile => Path.Combine(DataDir, "settings.json");

    public static void EnsureInit()
    {
        if (_initialized) return;
        _initialized = true;
        var exeDir = AppContext.BaseDirectory;
        var envDir = Environment.GetEnvironmentVariable("BIANLU_DATA_DIR");
        _portable = File.Exists(Path.Combine(exeDir, "portable.flag"));
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            _dataDir = envDir!;
            _portable = true;
        }
        else if (_portable)
        {
            _dataDir = Path.Combine(exeDir, "data");
        }
        else
        {
            _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BianLu");
        }
        _logDir = Path.Combine(_dataDir, "logs");

        if (_portable)
        {
            _defaultShots = Path.Combine(_dataDir, "截图");
            _defaultVideos = Path.Combine(_dataDir, "录屏");
        }
        else
        {
            var pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
            if (string.IsNullOrWhiteSpace(pictures)) pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrWhiteSpace(videos)) videos = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            _defaultShots = Path.Combine(pictures, "边录", "截图");
            _defaultVideos = Path.Combine(videos, "边录", "录屏");
        }
        try { Directory.CreateDirectory(_dataDir); Directory.CreateDirectory(_logDir); } catch { /* best effort */ }
    }
}
