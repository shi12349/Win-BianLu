using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows.Interop;
using System.Windows;

namespace BianLu;

/// <summary>Test-only switches activated by marker files next to the executable. Never present in the release folder.</summary>
public static class AppRuntime
{
#if DEBUG
    public static bool CuaDebug { get; } = System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "cua-debug.flag"));
    public static bool BridgeEnabled { get; } = CuaDebug || System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "bridge.flag"));
#else
    public static bool CuaDebug => false;
    public static bool BridgeEnabled => false;
#endif
}

public enum HotkeyAction
{
    RegionScreenshot,
    RegionRecordToggle,
}

public sealed class HotkeyManager : IDisposable
{
    private const int HotkeyScreenshot = 0x5A11;
    private const int HotkeyRecord = 0x5A12;
    private const int HotkeyRecordFallback = 0x5A13;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const int WM_HOTKEY = 0x0312;
    private readonly IntPtr _hwnd;
    private readonly HwndSource? _source;
    private readonly HwndSourceHook _hook;
    private bool _disposed;

    public bool ScreenshotRegistered { get; }
    public bool RecordRegistered { get; }
    public bool RecordUsesFallback { get; private set; }
    public event Action<HotkeyAction>? HotkeyPressed;

    public HotkeyManager(Window window)
    {
        _hwnd = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        _hook = Hook;
        _source?.AddHook(_hook);
        ScreenshotRegistered = Native.RegisterHotKey(_hwnd, HotkeyScreenshot, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x53); // S
        RecordRegistered = Native.RegisterHotKey(_hwnd, HotkeyRecord, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x52); // R
        if (!ScreenshotRegistered) Log.Warn($"全局快捷键 Ctrl+Alt+S 注册失败：{System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        if (!RecordRegistered)
        {
            int firstError = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
            // Ctrl+Alt+R is a popular shortcut; fall back to Ctrl+Shift+R so recording still has a hotkey.
            RecordRegistered = Native.RegisterHotKey(_hwnd, HotkeyRecordFallback, MOD_CONTROL | 0x0004 | MOD_NOREPEAT, 0x52); // Ctrl+Shift+R
            RecordUsesFallback = RecordRegistered;
            if (RecordRegistered)
                Log.Info($"Ctrl+Alt+R 已被其他程序占用（错误 {firstError}），录屏快捷键改用 Ctrl+Shift+R");
            else
                Log.Warn($"全局录屏快捷键注册失败：Ctrl+Alt+R 错误 {firstError}，Ctrl+Shift+R 错误 {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}");
        }
    }

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY)
        {
            int id = wParam.ToInt32();
            if (id == HotkeyScreenshot) HotkeyPressed?.Invoke(HotkeyAction.RegionScreenshot);
            else if (id == HotkeyRecord || id == HotkeyRecordFallback) HotkeyPressed?.Invoke(HotkeyAction.RegionRecordToggle);
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Native.UnregisterHotKey(_hwnd, HotkeyScreenshot); } catch { }
        try { Native.UnregisterHotKey(_hwnd, HotkeyRecord); } catch { }
        try { Native.UnregisterHotKey(_hwnd, HotkeyRecordFallback); } catch { }
        try { _source?.RemoveHook(_hook); } catch { }
    }
}

public static class StartupManager
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "BianLu";

    public static bool Apply(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (key == null) return false;
            if (enabled)
            {
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe)) return false;
                key.SetValue(ValueName, $"\"{exe}\" --autostart", Microsoft.Win32.RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("设置开机自动启动失败", ex);
            return false;
        }
    }
}

/// <summary>
/// Real write-access probes for save folders. Creating a directory or checking its ACL is not enough:
/// security tools and restricted launch environments can block file creation inside an otherwise existing folder.
/// </summary>
public static class FolderWriteCheck
{
    public static bool CanWrite(string? folder, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(folder))
        {
            error = "路径为空";
            return false;
        }
        string probe = "";
        try
        {
            Directory.CreateDirectory(folder);
            probe = Path.Combine(folder, ".bianlu_write_test_" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       1, FileOptions.DeleteOnClose))
            {
                stream.WriteByte(0);
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            if (probe.Length > 0)
            {
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
            }
        }
    }

    public static string FallbackFolder(bool video)
        => Path.Combine(AppPaths.DataDir, video ? "录屏" : "截图");

    public static bool SameFolder(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static string Explain(string label, string folder, string? error = null)
    {
        string message = $"{label}保存位置无法写入：\n{folder}\n\n" +
                         "系统拒绝了写入。请改选其他文件夹；如果该文件夹位于下载、桌面、文档、图片或视频目录，" +
                         "也可能是安全软件或当前运行环境限制了边录的写入权限。";
        if (!string.IsNullOrWhiteSpace(error)) message += "\n\n系统信息：" + error;
        return message;
    }
}

public static class OutputHelper
{
    public static string CreateUniquePath(string folder, string prefix, string extension)
    {
        Directory.CreateDirectory(folder);
        string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string basePath = Path.Combine(folder, $"{prefix}_{stamp}");
        string candidate = basePath + extension;
        int n = 2;
        while (File.Exists(candidate))
        {
            candidate = $"{basePath}_{n}{extension}";
            n++;
        }
        return candidate;
    }

    public static string FormatFileSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1048576.0:0.##} MB";
        return $"{bytes / 1073741824.0:0.##} GB";
    }

    public static string FormatDuration(TimeSpan t)
    {
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}";
        return $"{(int)t.TotalMinutes:00}:{t.Seconds:00}";
    }

    public static string RecordingMeta(Rectangle rect, int fps)
        => RecordingMeta(rect.Width, rect.Height, fps);

    public static string RecordingMeta(int width, int height, int fps)
    {
        string res;
        if (width >= 3840 || height >= 2160) res = "4K";
        else if (height >= 1440) res = "2K";
        else if (width >= 1920 || height >= 1080) res = "1080P";
        else if (width >= 1280 || height >= 720) res = "720P";
        else res = $"{width}×{height}";
        return $"{res} · {(fps == 0 ? "无上限" : fps + " FPS")}";
    }

    public static void OpenFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("打开文件失败：" + path, ex);
        }
    }

    public static void RevealInExplorer(string path)
    {
        try
        {
            string? folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(folder)) return;
            Directory.CreateDirectory(folder);
            if (File.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{path}\"",
                    UseShellExecute = true,
                });
            }
            else
            {
                Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
            }
        }
        catch (Exception ex)
        {
            Log.Error("打开文件夹失败：" + path, ex);
        }
    }
}
