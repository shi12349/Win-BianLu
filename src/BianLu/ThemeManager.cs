using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace BianLu;

/// <summary>
/// Runtime palette for the dark (original) and light themes. XAML colours are dynamic-resource brush keys
/// (ThemeBrush_XXXXXX); panel gradients are replaced per window. Switching the theme only swaps resources, so
/// every already-open window updates immediately.
/// </summary>
internal static class ThemeManager
{
    private static readonly string[] Tokens = { "0CFFFFFF", "0D192A", "0E1828", "0FFFFFFF", "101C2E", "132035", "1AFFFFFF", "1BFFFFFF", "1CFFFFFF", "1D314D", "1FFFFFFF", "20FF6B72", "20FFFFFF", "22334A", "2266DD", "22FFFFFF", "2366DB", "243147", "26FFFFFF", "2AFFFFFF", "2BFFFFFF", "2DFFFFFF", "2E7DFF", "2EFFFFFF", "2F7DFF", "36FFFFFF", "38D4C1", "3F8CFF", "40FF676F", "4A90FF", "4AFFFFFF", "4B91FF", "58FFFFFF", "66FFFFFF", "6AABFF", "6FAEFF", "70ABFF", "7188A7", "72FFFFFF", "73ACFF", "7489A8", "7F93B0", "7F94B2", "8195B3", "8DA1BE", "8EA2BF", "8FA3C0", "93A5BE", "99ACC8", "9DAEC6", "9FB2CF", "A6B5CB", "A8BAD4", "B8C9E4", "D9E3F5", "DCE7F8", "DDE6F6", "DDE7F7", "DDE8FA", "DE4650", "EDF3FF", "F2F6FF", "F4F7FF", "F4F8FF", "F8FAFF", "FCFFFFFF", "FF0A1220", "FF0B1321", "FF0D1625", "FF101929", "FF7279", "FF7A82", "FF7E85", "FF8D93", "FFB6BC", "FFC6CA", "FFC75E", "FFFFFF", "FFFFFFFF" };

    // Colours that are fills rather than light-coloured text and should remain light in the light theme.
    private static readonly Dictionary<string, string> LightOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["F4F8FF"] = "FFFFFF",
        ["DCE7F8"] = "FFFFFF",
    };

    private sealed class WindowState
    {
        public Action? Changed;
    }

    private static readonly Dictionary<Window, WindowState> States = new();
    private static bool _initialized;
    private static bool _eventsHooked;

    public static bool IsLight { get; private set; }
    public static AppTheme Requested { get; private set; } = AppTheme.System;

    public static void EnsureInitialized()
    {
        if (_initialized) return;
        Initialize(AppTheme.System);
    }

    public static void Initialize(AppTheme requested)
    {
        if (!_initialized)
        {
            _initialized = true;
            HookSystemEvents();
        }
        Requested = requested;
        ApplyEffective(ResolveLight(requested), notify: true);
    }

    public static void SetTheme(AppTheme requested)
    {
        EnsureInitialized();
        bool light = ResolveLight(requested);
        if (Requested == requested && IsLight == light) return;
        Requested = requested;
        ApplyEffective(light, notify: true);
    }

    /// <summary>Registers a window so its panel gradients are replaced when the theme changes.</summary>
    public static void Register(Window window, Action? changed = null)
    {
        EnsureInitialized();
        States[window] = new WindowState { Changed = changed };
        window.Closed += (_, _) => States.Remove(window);
        ApplyWindowTheme(window);
    }

    private static void HookSystemEvents()
    {
        if (_eventsHooked) return;
        _eventsHooked = true;
        try
        {
            Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) =>
            {
                if (Requested != AppTheme.System) return;
                var app = Application.Current;
                if (app == null) return;
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (Requested == AppTheme.System) ApplyEffective(ResolveLight(AppTheme.System), notify: true);
                }));
            };
        }
        catch
        {
            // SystemEvents is unavailable in some sessions; "system" still resolves the theme at startup.
        }
    }

    private static bool ResolveLight(AppTheme theme)
    {
        if (theme == AppTheme.Light) return true;
        if (theme == AppTheme.Dark) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is object value)
            {
                try { return Convert.ToInt32(value) != 0; } catch { }
            }
        }
        catch
        {
            // fall through to the Windows default
        }
        return true;
    }

    private static void ApplyEffective(bool light, bool notify)
    {
        IsLight = light;
        var resources = Application.Current?.Resources;
        if (resources != null)
        {
            foreach (string token in Tokens)
                resources["ThemeBrush_" + token] = MakeBrush(token, light);
        }

        foreach (var pair in new List<KeyValuePair<Window, WindowState>>(States))
            ApplyWindowTheme(pair.Key);

        if (!notify) return;
        foreach (var state in new List<WindowState>(States.Values))
        {
            try { state.Changed?.Invoke(); }
            catch (Exception ex) { Log.Warn("切换主题后刷新窗口失败：" + ex.Message); }
        }
    }

    private static void ApplyWindowTheme(Window window)
    {
        foreach (string key in new[] { "WinPanel", "PanelGradient", "CdPanel", "ToastPanelGradient" })
        {
            var brush = BuildPanelGradient(window, key, IsLight);
            if (brush != null) window.Resources[key] = brush;
        }
    }

    private static Brush? BuildPanelGradient(Window window, string key, bool light)
    {
        if (key == "WinPanel" && window is SettingsWindow)
            return Gradient(light ? Color.FromRgb(255, 255, 255) : Color.FromArgb(0xFD, 0x1B, 0x26, 0x3B),
                light ? Color.FromRgb(241, 245, 251) : Color.FromArgb(0xFD, 0x0D, 0x15, 0x25), 0, 1);
        if (key == "PanelGradient" && window is MainWindow)
            return Gradient(light ? Color.FromRgb(255, 255, 255) : Color.FromArgb(0xFF, 0x18, 0x23, 0x37),
                light ? Color.FromRgb(242, 246, 251) : Color.FromArgb(0xFF, 0x10, 0x19, 0x2A), 0, 0.985);
        if (key == "PanelGradient" && window is RecordingControlWindow)
            return Gradient(light ? Color.FromRgb(255, 255, 255) : Color.FromArgb(0xFF, 0x18, 0x24, 0x3A),
                light ? Color.FromRgb(243, 246, 251) : Color.FromArgb(0xFF, 0x10, 0x1A, 0x2B), 0, 1);
        if (key == "CdPanel" && window is CountdownWindow)
            return Gradient(light ? Color.FromArgb(0xFC, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0xFC, 0x1A, 0x25, 0x39),
                light ? Color.FromArgb(0xFD, 0xF4, 0xF7, 0xFC) : Color.FromArgb(0xFD, 0x0E, 0x17, 0x28), 0, 1);
        if (key == "ToastPanelGradient" && window is ToastWindow)
            return Gradient(light ? Color.FromArgb(0xFD, 255, 255, 255) : Color.FromArgb(0xFD, 0x1A, 0x25, 0x39),
                light ? Color.FromArgb(0xFD, 0xF3, 0xF6, 0xFB) : Color.FromArgb(0xFD, 0x0F, 0x18, 0x28), 0, 1);
        return null;
    }

    private static LinearGradientBrush Gradient(Color start, Color end, double x2, double y2)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(x2, y2) };
        brush.GradientStops.Add(new GradientStop(start, 0));
        brush.GradientStops.Add(new GradientStop(end, 1));
        brush.Freeze();
        return brush;
    }

    private static Brush MakeBrush(string token, bool light)
    {
        var color = ParseColor(token);
        if (light) color = ToLight(token, color);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color ParseColor(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6) return Color.FromArgb(255,
            Convert.ToByte(hex[..2], 16), Convert.ToByte(hex.Substring(2, 2), 16), Convert.ToByte(hex.Substring(4, 2), 16));
        return Color.FromArgb(Convert.ToByte(hex[..2], 16),
            Convert.ToByte(hex.Substring(2, 2), 16), Convert.ToByte(hex.Substring(4, 2), 16), Convert.ToByte(hex.Substring(6, 2), 16));
    }

    private static Color ToLight(string token, Color c)
    {
        if (LightOverrides.TryGetValue(token, out string? overridden)) return ParseColor(overridden);
        if (c.A < 0xFC)
        {
            // The original translucent tokens are mostly white overlays (hover tints, borders, glass).
            // On light surfaces they become subtle dark-navy overlays instead.
            return c.R >= 250 && c.G >= 250 && c.B >= 250
                ? Color.FromArgb(c.A, 15, 29, 48)
                : c;
        }
        if (c.R == 255 && c.G == 255 && c.B == 255) return c;

        int max = Math.Max(c.R, Math.Max(c.G, c.B));
        int min = Math.Min(c.R, Math.Min(c.G, c.B));
        int chroma = max - min;
        double l = (max + min) / 510.0;
        if (l >= 0.5)
        {
            if (chroma >= 70) return c; // saturated accent (blue buttons, red stop/warning accents)
            if (l >= 0.90) return Color.FromRgb(23, 32, 48);
            if (l >= 0.78) return Color.FromRgb(36, 51, 72);
            if (l >= 0.65) return Color.FromRgb(55, 72, 95);
            return Color.FromRgb(75, 93, 116);
        }
        if (chroma >= 70) return c;
        if (l <= 0.10) return Color.FromRgb(245, 247, 251);
        if (l <= 0.15) return Color.FromRgb(240, 243, 248);
        return Color.FromRgb(229, 234, 242);
    }
}
