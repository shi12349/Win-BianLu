#if DEBUG
using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace BianLu;

/// <summary>
/// Test-only command file bridge, active only when "cua-debug.flag" sits next to the executable.
/// It lets automated UI tests drive flows without synthesizing system-level input; release builds never
/// contain that marker file so the bridge stays dormant.
/// </summary>
public sealed class CuaTestBridge : IDisposable
{
    private readonly AppController _controller;
    private readonly DispatcherTimer? _timer;
    private readonly string? _commandFile;
    private bool _busy;
    private bool _disposed;

    public CuaTestBridge(AppController controller)
    {
        _controller = controller;
        if (!AppRuntime.BridgeEnabled) return;
        string dir = AppPaths.DataDir;
        Directory.CreateDirectory(dir);
        _commandFile = Path.Combine(dir, "debug-command.txt");
        _timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(120) };
        _timer.Tick += Timer_Tick;
        _timer.Start();
        WriteResponse("READY");
    }

    private async void Timer_Tick(object? sender, EventArgs e)
    {
        if (_busy || _disposed || _commandFile == null || !File.Exists(_commandFile)) return;
        string command;
        try
        {
            command = File.ReadAllText(_commandFile).Trim();
            File.Delete(_commandFile);
        }
        catch
        {
            return;
        }
        if (command.Length == 0) return;
        _busy = true;
        string response;
        try
        {
            response = "OK " + await ProcessAsync(command);
        }
        catch (Exception ex)
        {
            Log.Error("CUA 测试命令失败：" + command, ex);
            response = "ERR " + ex.Message;
        }
        _busy = false;
        WriteResponse(response);
    }

    private async Task<string> ProcessAsync(string command)
    {
        int colon = command.IndexOf(':');
        string op = (colon >= 0 ? command[..colon] : command).Trim().ToLowerInvariant();
        string arg = colon >= 0 ? command[(colon + 1)..].Trim() : "";
        switch (op)
        {
            case "expand":
                _controller.DebugSetExpanded(true);
                await Task.Delay(420);
                return "expanded";
            case "expandnow":
                _controller.DebugSetExpandedImmediate(true);
                await Task.Delay(200);
                return "expanded-immediate";
            case "collapsenow":
                _controller.DebugSetExpandedImmediate(false);
                await Task.Delay(200);
                return "collapsed-immediate";
            case "showonly":
                _controller.DebugShowFlyoutOnly();
                await Task.Delay(250);
                return "flyout-shown-only";
            case "resizeonly":
                _controller.DebugResizeOnly();
                await Task.Delay(250);
                return "resized-only";
            case "opacity":
                if (!double.TryParse(arg, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var factor))
                    return "ERR usage opacity:0.55";
                _controller.DebugSetSurfaceOpacity(factor);
                await Task.Delay(180);
                return "opacity " + factor.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            case "theme":
                if (!Enum.TryParse<AppTheme>(arg, true, out var theme)) return "ERR usage theme:Light";
                ThemeManager.SetTheme(theme);
                await Task.Delay(220);
                return "theme " + theme + " light=" + ThemeManager.IsLight;
            case "orbsize":
                if (!int.TryParse(arg, out int orbPercent)) return "ERR usage orbsize:120";
                _controller.DebugSetOrbSize(orbPercent);
                await Task.Delay(240);
                return "orbsize " + orbPercent;
            case "collapse":
                _controller.DebugSetExpanded(false);
                await Task.Delay(360);
                return "collapsed";
            case "action":
                if (!Enum.TryParse<DockAction>(arg, ignoreCase: true, out var action))
                    return "ERR unknown action " + arg;
                await _controller.HandleActionAsync(action);
                return "action " + action;
            case "snapshot":
                _controller.DebugSnapshot(arg);
                return "snapshot " + arg;
            case "state":
                return _controller.DebugState();
            case "placement":
                var bits = arg.Split(',');
                if (bits.Length != 2 || !Enum.TryParse<DockSide>(bits[0], true, out var side) ||
                    !double.TryParse(bits[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var y))
                    return "ERR usage placement:Left,0.5";
                _controller.DebugSetPlacement(side, y);
                await Task.Delay(220);
                return "placement " + side + " " + y.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            case "hide":
                _controller.DebugHideDock();
                await Task.Delay(160);
                return "hidden";
            case "show":
                _controller.DebugShowDock();
                await Task.Delay(220);
                return "shown";
            case "exclusion":
                bool exclude = arg != "off" && arg != "0" && arg != "false";
                return _controller.DebugSetControlExclusion(exclude) ? "exclusion " + (exclude ? "on" : "off") : "ERR no active record control";
            default:
                return "ERR unknown command " + op;
        }
    }

    private void WriteResponse(string text)
    {
        try
        {
            File.WriteAllText(Path.Combine(AppPaths.DataDir, "debug-response.txt"), text);
        }
        catch { /* test helper only */ }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _timer?.Stop(); } catch { }
    }
}
#endif
