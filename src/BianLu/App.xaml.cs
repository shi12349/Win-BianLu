using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace BianLu;

public partial class App : Application
{
    private const string MutexName = @"Local\BianLu.SingleInstance.v1";
    private const string ShowEventName = @"Local\BianLu.ShowDock.v1";
    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _listenCts;
    private AppController? _controller;

    static App()
    {
        // The UI is small; software rendering keeps CPU/GPU use low and, importantly, avoids creating a
        // hardware Direct3D device that causes third-party game overlays (e.g. GamePP / GPP64.dll) to inject
        // themselves into this process and crash it on some machines.
        System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        AppPaths.EnsureInit();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("AppDomain 未处理异常", args.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, args) => { Log.Error("未观察到的任务异常", args.Exception); args.SetObserved(); };

        int selfTestIndex = Array.IndexOf(e.Args, "--self-test");
        if (selfTestIndex >= 0)
        {
            string outDir = selfTestIndex + 1 < e.Args.Length
                ? Path.GetFullPath(e.Args[selfTestIndex + 1])
                : Path.Combine(Path.GetTempPath(), "BianLuSelfTest");
            _ = RunSelfTestAsync(outDir);
            return;
        }
        int mediaTestIndex = Array.IndexOf(e.Args, "--media-self-test");
        if (mediaTestIndex >= 0)
        {
            string outDir = mediaTestIndex + 1 < e.Args.Length
                ? Path.GetFullPath(e.Args[mediaTestIndex + 1])
                : Path.Combine(Path.GetTempPath(), "BianLuMediaSelfTest");
            _ = RunMediaSelfTestAsync(outDir);
            return;
        }
        int renderIndex = Array.IndexOf(e.Args, "--render-settings");
        if (renderIndex >= 0)
        {
            string outFile = renderIndex + 1 < e.Args.Length
                ? Path.GetFullPath(e.Args[renderIndex + 1])
                : Path.Combine(Path.GetTempPath(), "bianlu-settings.png");
            _ = RunRenderSettingsAsync(outFile);
            return;
        }

        try
        {
            _mutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
            if (!createdNew)
            {
                SignalExistingInstance();
                Shutdown(0);
                return;
            }
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName, out _);
            _listenCts = new CancellationTokenSource();
            _ = ListenForShowRequestsAsync(_showEvent, _listenCts.Token);

            var settings = SettingsStore.Load();
            ThemeManager.Initialize(settings.Theme);
            _controller = new AppController(settings);
        }
        catch (Exception ex)
        {
            Log.Error("应用启动失败", ex);
            MessageBox.Show("边录启动失败：\n" + ex.Message + "\n\n详细信息已写入日志：" + AppPaths.LogDir,
                "边录", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private async Task RunSelfTestAsync(string outDir)
    {
        int code = 1;
        try
        {
            code = await DiagnosticsRunner.RunAsync(outDir);
        }
        catch (Exception ex)
        {
            Log.Error("自检执行异常", ex);
            try { File.WriteAllText(Path.Combine(outDir, "fatal.txt"), ex.ToString()); } catch { }
        }
        Shutdown(code);
    }

    private async Task RunMediaSelfTestAsync(string outDir)
    {
        int code = 1;
        try
        {
            code = await MediaDiagnostics.RunAsync(outDir);
        }
        catch (Exception ex)
        {
            Log.Error("媒体自检执行异常", ex);
            try { File.WriteAllText(Path.Combine(outDir, "media-fatal.txt"), ex.ToString()); } catch { }
        }
        Shutdown(code);
    }

    private async Task RunRenderSettingsAsync(string outFile)
    {
        int code = 1;
        try
        {
            await PreviewRenderer.RenderSettingsAsync(outFile);
            code = 0;
        }
        catch (Exception ex)
        {
            Log.Error("渲染设置预览失败", ex);
            try { File.WriteAllText(outFile + ".error.txt", ex.ToString()); } catch { }
        }
        Shutdown(code);
    }

    private static void SignalExistingInstance()
    {
        try
        {
            using var ev = EventWaitHandle.OpenExisting(ShowEventName);
            ev.Set();
        }
        catch
        {
            MessageBox.Show("边录已经在本机运行。\n请在桌面右下角的系统托盘中双击「边录」图标来显示悬浮球。", "边录",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async Task ListenForShowRequestsAsync(EventWaitHandle ev, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool signaled = await Task.Run(() =>
                {
                    try { return ev.WaitOne(450); }
                    catch { return false; }
                }, token).ConfigureAwait(false);
                if (!signaled) continue;
                await Dispatcher.BeginInvoke(new Action(() => _controller?.ShowDockFromSecondInstance()));
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("监听单实例唤醒失败：" + ex.Message); }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("未处理的界面异常", e.Exception);
        if (_controller != null)
        {
            e.Handled = true;
            try { _controller.NotifyError("出现了一点问题", e.Exception.Message); } catch { }
        }
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        try { _controller?.ShutdownForSessionEnding(); } catch { }
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _listenCts?.Cancel(); } catch { }
        try { _controller?.Dispose(); } catch { }
        try { _showEvent?.Dispose(); } catch { }
        try { _mutex?.ReleaseMutex(); } catch { }
        try { _mutex?.Dispose(); } catch { }
        _listenCts?.Dispose();
        base.OnExit(e);
    }
}
