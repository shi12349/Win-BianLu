using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace BianLu;

/// <summary>Coordinates the floating dock, tray icon, hotkeys, capture overlays and recording session.</summary>
public sealed class AppController : IDisposable
{
    private AppSettings _settings;
    private readonly MainWindow _dock;
    private readonly ToastWindow _toast;
    private readonly TrayIcon _tray;
    private readonly HotkeyManager _hotkeys;

    private RecordingSession? _session;
    private RecordingControlWindow? _recordControl;
    private RecordingBorder? _border;
    private CountdownWindow? _countdown;
    private SettingsWindow? _settingsWindow;
    private DispatcherTimer? _recUiTimer;
    private int _lastUiSecond = -1;
    private bool _lastUiPaused;
    private bool _busy;
    private bool _stopping;
    private bool _exiting;
    private bool _settingsOpen;
    private bool _disposed;
#if DEBUG
    private CuaTestBridge? _testBridge;
#endif

    private bool IsRecording => _session != null;

    public AppController(AppSettings settings)
    {
        AppPaths.EnsureInit();
        _settings = settings.Clone();
        _settings.Normalize();

        _dock = new MainWindow(_settings.DockEdge, _settings.DockY);
        _dock.SetSurfaceOpacity(_settings.SurfaceOpacity);
        _dock.SetOrbSizePercent(_settings.OrbSizePercent);
        _dock.ActionRequested += OnDockAction;
        _dock.PlacementChanged += OnDockPlacementChanged;
        _dock.Show();

        _toast = new ToastWindow();
        _tray = new TrayIcon();
        _tray.ActionRequested += OnTrayAction;
        _tray.ToggleDockRequested += (_, _) => ToggleDockVisibility();

        _hotkeys = new HotkeyManager(_dock);
        _hotkeys.HotkeyPressed += OnHotkeyPressed;

        if (_settings.LaunchOnStartup && !StartupManager.Apply(true))
        {
            // Do not keep reporting auto-start as enabled when its registry value cannot be written.
            _settings.LaunchOnStartup = false;
            SettingsStore.Save(_settings);
            Log.Warn("开机自动启动注册失败，已同步关闭该设置。");
        }
        UpdateTray();
#if DEBUG
        _testBridge = new CuaTestBridge(this);
#endif
        Log.Info($"边录启动：边={_settings.DockEdge} Y={_settings.DockY:0.000} 帧率={(_settings.Fps == 0 ? "无上限" : _settings.Fps.ToString())} 分辨率={_settings.ResolutionPreset} 音频={_settings.AudioMode} 快捷键截屏={_hotkeys.ScreenshotRegistered} 录屏={_hotkeys.RecordRegistered} 渲染=SoftwareOnly");
#if DEBUG
        if (Environment.GetEnvironmentVariable("BIANLU_TEST_OPEN_SETTINGS") == "1" ||
            Array.IndexOf(Environment.GetCommandLineArgs(), "--test-settings") >= 0)
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(OpenSettings));
#endif
    }

    public void ShowDockFromSecondInstance()
    {
        if (_exiting) return;
        if (_session != null) _recordControl?.SetVisibleForTray(true);
        else _dock.ShowDock();
        UpdateTray();
    }

    private void UpdateTray()
    {
        if (_disposed) return;
        bool visibleForTray = _session != null ? (_recordControl?.IsVisible ?? false) : !_dock.IsHidden;
        _tray.SetState(_session != null, _session?.IsPaused ?? false, visibleForTray);
    }

    private void OnTrayAction(DockAction action) => OnDockAction(_tray, action);

    private void OnHotkeyPressed(HotkeyAction action)
    {
        if (_exiting) return;
        if (action == HotkeyAction.RegionScreenshot)
        {
            OnDockAction(_hotkeys, DockAction.RegionScreenshot);
        }
        else
        {
            if (_session != null) OnDockAction(_hotkeys, DockAction.StopRecording);
            else OnDockAction(_hotkeys, DockAction.RegionRecord);
        }
    }

    private async void OnDockAction(object? sender, DockAction action) => await HandleActionAsync(action);

    internal async Task HandleActionAsync(DockAction action)
    {
        try
        {
            if (action == DockAction.Exit)
            {
                await ExitAsync();
                return;
            }
            if (action == DockAction.TogglePause)
            {
                TogglePause();
                return;
            }
            if (action == DockAction.StopRecording)
            {
                await StopRecordingAsync();
                return;
            }
            if (_exiting) return;
            if (_busy || _settingsOpen)
            {
                if (_settingsWindow != null && action == DockAction.Settings) _settingsWindow.Activate();
                return;
            }
            if (_session != null)
            {
                if (action == DockAction.Settings) ShowToast(ToastKind.Info, "正在录屏", "请先结束当前录屏，再打开设置。");
                else if (action == DockAction.RegionScreenshot || action == DockAction.FullScreenshot)
                    ShowToast(ToastKind.Info, "正在录屏", "请先停止当前录屏，再进行截图。");
                else if (action == DockAction.RegionRecord || action == DockAction.FullRecord)
                    ShowToast(ToastKind.Info, "正在录屏", "请先停止当前录屏，再开始新的录制。");
                return;
            }
            switch (action)
            {
                case DockAction.RegionScreenshot:
                    await CaptureRegionAsync(record: false);
                    break;
                case DockAction.FullScreenshot:
                    await CaptureFullAsync();
                    break;
                case DockAction.RegionRecord:
                    await CaptureRegionAsync(record: true);
                    break;
                case DockAction.FullRecord:
                    await StartFullRecordingAsync();
                    break;
                case DockAction.Settings:
                    OpenSettings();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error("操作失败：" + action, ex);
            if (!_exiting)
            {
                if (_session == null && _dock.IsHidden) _dock.ShowAfterCapture();
                ShowErrorToast("操作没有完成", FriendlyError(ex));
            }
        }
    }

    private static string FriendlyError(Exception ex)
    {
        if (ex is COMException || ex.Message.Contains("0x", StringComparison.OrdinalIgnoreCase))
            return "系统编码或截图组件暂时不可用，请稍后重试。";
        return string.IsNullOrWhiteSpace(ex.Message) ? "发生未知错误，请查看日志。" : ex.Message;
    }

    private bool TryBeginBusy()
    {
        if (_busy || _settingsOpen || _session != null || _exiting) return false;
        _busy = true;
        return true;
    }

    private void EndBusy() => _busy = false;

    private void ToggleDockVisibility()
    {
        if (_exiting) return;
        if (_session != null)
        {
            var control = _recordControl;
            if (control != null) control.SetVisibleForTray(!control.IsVisible);
        }
        else
        {
            if (_dock.IsHidden) _dock.ShowDock();
            else _dock.HideDock();
        }
        UpdateTray();
    }

    // ------------------------------- Screenshots -------------------------------

    private async Task CaptureFullAsync()
    {
        if (!TryBeginBusy()) return;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(_dock).Handle;
            var (monitor, _) = Native.GetMonitorRectangles(hwnd);
            _toast.HideImmediately();
            await _dock.HideForCaptureAsync(95);
            Bitmap? bmp = null;
            try
            {
                bmp = ScreenCapture.CaptureBitmap(monitor, _settings.ScreenshotIncludeCursor);
            }
            finally
            {
                _dock.ShowAfterCapture();
            }
            if (bmp != null) SaveScreenshotAndToast(bmp, monitor);
        }
        finally
        {
            EndBusy();
        }
    }

    private async Task CaptureRegionAsync(bool record)
    {
        if (!TryBeginBusy()) return;
        bool dockHandled = false;
        try
        {
            _toast.HideImmediately();
            await _dock.HideForCaptureAsync(90);
            var virtualBounds = Native.GetVirtualScreenBounds();
            Rectangle? chosen = null;
            using (var background = ScreenCapture.CaptureBitmap(virtualBounds, includeCursor: false))
            using (var selector = new RegionSelectorForm(background, virtualBounds, record))
            {
                var dialogResult = selector.ShowDialog();
                if (dialogResult == WinForms.DialogResult.OK && selector.Confirmed)
                    chosen = selector.SelectedScreenRect;
            }
            if (chosen is not Rectangle rect)
            {
                _dock.ShowAfterCapture();
                dockHandled = true;
                return;
            }
            rect = ScreenCapture.Normalize(rect);
            if (rect.Width < 24 || rect.Height < 24)
            {
                _dock.ShowAfterCapture();
                dockHandled = true;
                return;
            }
            if (record)
            {
                await StartRecordingFlowAsync(rect, fullScreen: false, "区域录制");
                dockHandled = true;
            }
            else
            {
                await Task.Delay(55);
                Bitmap? shot = null;
                try
                {
                    shot = ScreenCapture.CaptureBitmap(rect, _settings.ScreenshotIncludeCursor);
                }
                finally
                {
                    _dock.ShowAfterCapture();
                    dockHandled = true;
                }
                if (shot != null) SaveScreenshotAndToast(shot, rect);
            }
        }
        finally
        {
            if (!dockHandled && _session == null) _dock.ShowAfterCapture();
            EndBusy();
        }
    }

    private void SaveScreenshotAndToast(Bitmap bmp, Rectangle sourceRegion)
    {
        using (bmp)
        {
            string configuredFolder = _settings.EffectiveScreenshotFolder;
            string path;
            bool redirected = false;
            try
            {
                path = SaveScreenshotToFolder(bmp, configuredFolder);
            }
            catch (Exception ex) when (IsSaveLocationFailure(ex))
            {
                Log.Warn($"截图保存失败（{configuredFolder}）：{ex.Message}；尝试转存到边录数据目录");
                string fallback = FolderWriteCheck.FallbackFolder(video: false);
                if (FolderWriteCheck.SameFolder(configuredFolder, fallback)) throw;
                try
                {
                    path = SaveScreenshotToFolder(bmp, fallback);
                    redirected = true;
                }
                catch (Exception fallbackEx)
                {
                    throw new IOException($"截图无法保存。所选位置不可写：{configuredFolder}；备用位置也不可写：{fallback}。" +
                                          "请到“设置”更换保存位置，或在安全软件中允许边录写入。", fallbackEx);
                }
            }
            long size = new FileInfo(path).Length;
            bool copied = false;
            if (_settings.CopyScreenshotToClipboard) copied = TryCopyBitmapToClipboard(bmp);
            string title = copied ? "截图已保存 · 已复制到剪贴板" : "截图已保存";
            string subtitle = copied
                ? $"{bmp.Width} × {bmp.Height} · {OutputHelper.FormatFileSize(size)}"
                : $"{Path.GetFileName(path)} · {bmp.Width} × {bmp.Height} · {OutputHelper.FormatFileSize(size)}";
            if (redirected)
            {
                title = copied ? "原位置不可写 · 已转存并复制" : "原保存位置不可写 · 已转存";
                subtitle = $"已转存到边录数据目录\\截图 · {bmp.Width} × {bmp.Height} · {OutputHelper.FormatFileSize(size)}";
            }
            var work = Native.GetMonitorRectanglesFromRectangle(sourceRegion).Work;
            _toast.ShowToast(redirected ? ToastKind.Info : ToastKind.Success, title, subtitle, "打开图片", () => OutputHelper.OpenFile(path),
                "打开文件夹", () => OutputHelper.RevealInExplorer(path), path, work, 5600);
            Log.Info($"截图已保存：{path} ({bmp.Width}x{bmp.Height}, {size} bytes, copied={copied}, redirected={redirected}, configured={configuredFolder})");
        }
    }

    private static string SaveScreenshotToFolder(Bitmap bmp, string folder)
    {
        string path = OutputHelper.CreateUniquePath(folder, "截图", ".png");
        bmp.Save(path, ImageFormat.Png);
        return path;
    }

    private static bool IsSaveLocationFailure(Exception ex)
        => ex is UnauthorizedAccessException || ex is IOException || ex is ExternalException || ex is NotSupportedException;

    private static bool TryCopyBitmapToClipboard(Bitmap bmp)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            IntPtr hBitmap = IntPtr.Zero;
            try
            {
                hBitmap = bmp.GetHbitmap();
                var source = Imaging.CreateBitmapSourceFromHBitmap(hBitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                Clipboard.SetImage(source);
                return true;
            }
            catch (Exception ex)
            {
                if (attempt == 1) Log.Warn("复制截图到剪贴板失败：" + ex.Message);
                Thread.Sleep(45);
            }
            finally
            {
                if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            }
        }
        return false;
    }

    // ------------------------------- Recording -------------------------------

    private async Task StartFullRecordingAsync()
    {
        if (!TryBeginBusy()) return;
        try
        {
            IntPtr hwnd = new WindowInteropHelper(_dock).Handle;
            var (monitor, _) = Native.GetMonitorRectangles(hwnd);
            _toast.HideImmediately();
            await _dock.HideForCaptureAsync(85);
            await StartRecordingFlowAsync(monitor, fullScreen: true, "全屏录制");
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>
    /// Starts a recording after an optional countdown. The caller must be holding the busy flag and must have
    /// hidden (or be about to hide) the idle dock.
    /// </summary>
    private async Task StartRecordingFlowAsync(Rectangle region, bool fullScreen, string targetLabel)
    {
        var snapshot = _settings.Clone();
        snapshot.Normalize();
        region = ScreenCapture.Normalize(region);
        if (region.Width < 24 || region.Height < 24)
        {
            _dock.ShowAfterCapture();
            throw new InvalidOperationException("选择的录制区域太小。");
        }
        var evenRect = new Rectangle(region.X, region.Y, region.Width & ~1, region.Height & ~1);
        var previewSize = RecordingResolution.OutputSize(evenRect.Size, snapshot.ResolutionPreset);
        string meta = OutputHelper.RecordingMeta(previewSize.Width, previewSize.Height, snapshot.Fps);
        string outputFolder = snapshot.EffectiveVideoFolder;
        if (!FolderWriteCheck.CanWrite(outputFolder, out string folderError))
        {
            string fallback = FolderWriteCheck.FallbackFolder(video: true);
            Log.Warn($"录屏保存位置不可写：{outputFolder}（{folderError}）；尝试转存到 {fallback}");
            string fallbackError = "";
            if (FolderWriteCheck.SameFolder(outputFolder, fallback) || !FolderWriteCheck.CanWrite(fallback, out fallbackError))
            {
                _dock.ShowAfterCapture();
                ShowErrorToast("无法开始录屏：保存位置不可写",
                    $"所选录屏保存位置无法写入：{outputFolder}。请到设置更换保存位置，或在安全软件中允许边录写入。");
                Log.Error($"录屏保存位置不可写：{outputFolder}；备用位置不可用：{fallback}（{fallbackError}）");
                return;
            }
            outputFolder = fallback;
        }
        if (snapshot.CountdownSeconds > 0)
        {
            try
            {
                _countdown = new CountdownWindow();
                await _countdown.RunAsync(snapshot.CountdownSeconds, region, targetLabel, meta);
                _countdown.Close();
            }
            finally
            {
                _countdown = null;
            }
            await Task.Delay(75);
        }
        if (_exiting)
        {
            _dock.ShowAfterCapture();
            return;
        }
        string outputPath = OutputHelper.CreateUniquePath(outputFolder, "录屏", ".mp4");
        RecordingSession session;
        try
        {
            session = new RecordingSession(region, outputPath, snapshot.Fps, snapshot.Quality, snapshot.RecordingIncludeCursor,
                snapshot.ResolutionPreset, snapshot.AudioMode, snapshot.EncoderMode);
        }
        catch (Exception ex)
        {
            _dock.ShowAfterCapture();
            Log.Error("创建录制会话失败", ex);
            throw new InvalidOperationException("无法创建录制任务：" + ex.Message, ex);
        }

        CloseRecordControl();
        var control = new RecordingControlWindow();
        control.ActionRequested += OnDockAction;
        _recordControl = control;
        IntPtr dockHwnd = new WindowInteropHelper(_dock).Handle;
        var (_, controlWork) = Native.GetMonitorRectangles(dockHwnd);
        double controlScale = Native.GetScale(dockHwnd);
        control.ShowOnEdge(_dock.DockEdge, _dock.DockY, controlWork, controlScale,
            OutputHelper.RecordingMeta(session.OutputWidth, session.OutputHeight, session.Fps));
        RecordingBorder? border = null;
        if (!fullScreen)
        {
            try { border = new RecordingBorder(session.SourceRect); } catch (Exception ex) { Log.Warn("无法显示区域边框：" + ex.Message); }
        }
        try
        {
            // Give DWM a moment to apply the capture exclusion and the new record widget before the first frame.
            await Task.Delay(170);
            await session.StartAsync();
        }
        catch (Exception ex)
        {
            border?.Dispose();
            try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
            CloseRecordControl();
            _dock.ShowDock();
            Log.Error("启动录屏失败", ex);
            bool locationError = ex is UnauthorizedAccessException || ex is IOException;
            ShowErrorToast("无法开始录屏", locationError
                ? "无法在保存位置创建视频文件：" + ex.Message + "。请到设置更换保存位置，或在安全软件中允许边录写入。"
                : "系统视频编码器初始化失败，请确认 Windows 版本后重试。");
            return;
        }

        if (_exiting)
        {
            try { await session.StopAsync(); } catch { }
            border?.Dispose();
            CloseRecordControl();
            _dock.ShowDock();
            return;
        }

        _border?.Dispose();
        _border = border;
        _session = session;
        _stopping = false;
        _lastUiSecond = -1;
        _lastUiPaused = false;
        control.UpdateRecordingUi(TimeSpan.Zero, false);
        StartRecordingTimer();
        UpdateTray();
        Log.Info($"开始录屏：捕获 {session.SourceRect.Width}x{session.SourceRect.Height}@{session.SourceRect.X},{session.SourceRect.Y} → 输出 {session.OutputWidth}x{session.OutputHeight}, 帧率={(session.Fps == 0 ? "无上限" : session.Fps.ToString())}, 标称={session.NominalFps}, quality={session.Quality}, bitrate={session.Bitrate}, 编码模式={session.EncoderMode}, 实际编码={session.EncoderBackend}, 音频模式={session.AudioMode}, 实际音频={session.AudioRecorded}（{session.AudioSourceSummary}）, 音频码率={session.AudioBitrate}, capture={session.CaptureBackend}, controlExcluded={control.IsCaptureExcluded}, -> {session.OutputPath}");
    }

    private void CloseRecordControl()
    {
        var control = _recordControl;
        _recordControl = null;
        if (control == null) return;
        try { control.ActionRequested -= OnDockAction; } catch { }
        try { control.CloseControl(); } catch (Exception ex) { Log.Warn("关闭录屏控件失败：" + ex.Message); }
    }

    private void StartRecordingTimer()
    {
        if (_recUiTimer == null)
        {
            _recUiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(110) };
            _recUiTimer.Tick += RecordingUiTimer_Tick;
        }
        _recUiTimer.Start();
    }

    private void RecordingUiTimer_Tick(object? sender, EventArgs e)
    {
        var session = _session;
        if (session == null || _stopping)
        {
            _recUiTimer?.Stop();
            return;
        }
        if (session.Completion.IsCompleted)
        {
            _recUiTimer?.Stop();
            _ = HandleUnexpectedSessionEndAsync(session);
            return;
        }
        bool paused = session.IsPaused;
        if (paused)
        {
            if (!_lastUiPaused)
            {
                _recordControl?.UpdateRecordingUi(session.ActiveElapsed, true);
                _lastUiPaused = true;
            }
        }
        else
        {
            var elapsed = session.ActiveElapsed;
            int seconds = (int)elapsed.TotalSeconds;
            int bucket = seconds + (elapsed.TotalHours >= 1 ? 100000 : 0);
            if (bucket != _lastUiSecond || _lastUiPaused)
            {
                _recordControl?.UpdateRecordingUi(elapsed, false);
                _lastUiSecond = bucket;
                _lastUiPaused = false;
            }
        }
    }

    private void TogglePause()
    {
        var session = _session;
        if (session == null || _stopping || _exiting) return;
        if (session.IsPaused)
        {
            session.Resume();
            _recordControl?.UpdateRecordingUi(session.ActiveElapsed, false);
            _border?.SetPaused(false);
            _lastUiPaused = false;
            _lastUiSecond = -1;
        }
        else
        {
            session.Pause();
            _recordControl?.UpdateRecordingUi(session.ActiveElapsed, true);
            _border?.SetPaused(true);
            _lastUiPaused = true;
        }
        UpdateTray();
    }

    private async Task StopRecordingAsync()
    {
        var session = _session;
        if (session == null || _stopping) return;
        _stopping = true;
        _recUiTimer?.Stop();
        _recordControl?.ShowSavingState();
        var stoppingWork = Native.GetMonitorRectanglesFromRectangle(session.SourceRect).Work;
        RecordingCompletedEventArgs result;
        try
        {
            result = await session.StopAsync();
        }
        catch (Exception ex)
        {
            Log.Error("停止录屏时出错", ex);
            result = new RecordingCompletedEventArgs { Success = false, Error = ex.Message, OutputPath = session.OutputPath };
        }
        _session = null;
        _stopping = false;
        _border?.Dispose();
        _border = null;
        CloseRecordControl();
        _dock.ShowDock();
        UpdateTray();
        CompleteRecordingToast(result, stoppingWork);
    }

    private async Task HandleUnexpectedSessionEndAsync(RecordingSession session)
    {
        if (_stopping || !ReferenceEquals(_session, session)) return;
        var work = Native.GetMonitorRectanglesFromRectangle(session.SourceRect).Work;
        RecordingCompletedEventArgs result;
        try { result = await session.Completion; }
        catch (Exception ex) { result = new RecordingCompletedEventArgs { Success = false, Error = ex.Message, OutputPath = session.OutputPath }; }
        if (!ReferenceEquals(_session, session)) return;
        _session = null;
        _stopping = false;
        _border?.Dispose();
        _border = null;
        CloseRecordControl();
        _dock.ShowDock();
        UpdateTray();
        CompleteRecordingToast(result, work);
    }

    private void CompleteRecordingToast(RecordingCompletedEventArgs result, Rectangle work)
    {
        long size = 0;
        try { if (File.Exists(result.OutputPath)) size = new FileInfo(result.OutputPath).Length; } catch { }
        if (result.Success && File.Exists(result.OutputPath))
        {
            Log.Info($"录屏已保存：{result.OutputPath} 输出={result.OutputWidth}x{result.OutputHeight} 请求帧率={(result.RequestedFps == 0 ? "无上限" : result.RequestedFps.ToString())} 有效fps={result.EffectiveFps:0.0} 帧={result.FramesWritten} 时长={result.Duration} 大小={size} 编码={result.EncoderBackend} 音频={result.AudioRecorded}（{result.AudioSourceSummary}）");
            if (_exiting) return;
            string subtitle = $"{Path.GetFileName(result.OutputPath)} · {OutputHelper.FormatDuration(result.Duration)} · {OutputHelper.FormatFileSize(size)}";
            var path = result.OutputPath;
            bool redirected = !FolderWriteCheck.SameFolder(Path.GetDirectoryName(path), _settings.EffectiveVideoFolder);
            bool audioUnavailable = !result.AudioRecorded && _settings.AudioMode != AudioCaptureMode.Off;
            string title = audioUnavailable ? "录屏已保存（仅画面）" : "录屏已保存";
            if (redirected)
            {
                title = audioUnavailable ? "原位置不可写 · 已转存（仅画面）" : "原位置不可写 · 录屏已转存";
                subtitle = $"已转存到边录数据目录\\录屏 · {OutputHelper.FormatDuration(result.Duration)} · {OutputHelper.FormatFileSize(size)}";
            }
            _toast.ShowToast(ToastKind.Recording, title, subtitle,
                "播放", () => OutputHelper.OpenFile(path),
                "打开文件夹", () => OutputHelper.RevealInExplorer(path),
                null, work, 6500);
        }
        else
        {
            Log.Error("录屏保存失败：" + (result.Error ?? "未知错误"));
            if (_exiting) return;
            ShowErrorToast("录屏保存失败", result.Error ?? "没有采集到有效画面，请检查录屏区域后重试。");
        }
    }

    // ------------------------------- Settings / toasts -------------------------------

    private void OpenSettings()
    {
        if (_settingsOpen || _busy || _session != null || _exiting) return;
        _settingsOpen = true;
        _dock.CollapseInstant();
        var original = _settings.Clone();
        original.Normalize();
        var window = new SettingsWindow(original, _hotkeys.RecordUsesFallback ? "Shift" : "Alt",
            ApplyPreviewSettings);
        _settingsWindow = window;
        bool accepted = false;
        try
        {
            bool? result = window.ShowDialog();
            if (result == true && window.Saved && window.ResultSettings != null)
            {
                accepted = true;
                // Discard live-preview state first so ApplySettings compares startup state against what was
                // actually saved before this dialog opened.
                _settings = original.Clone();
                ApplySettings(window.ResultSettings);
            }
        }
        finally
        {
            if (!accepted) ApplyPreviewSettings(original);
            _settingsWindow = null;
            _settingsOpen = false;
            if (!_exiting && _session == null)
            {
                _dock.ShowDock();
                UpdateTray();
            }
        }
    }

    /// <summary>
    /// Applies an unsaved SettingsWindow snapshot to the running app. This never writes settings.json or
    /// registers startup: Cancel calls it again with the snapshot taken before the dialog opened.
    /// </summary>
    private void ApplyPreviewSettings(AppSettings incoming)
    {
        incoming.Normalize();
        _settings = incoming.Clone();
        _settings.Normalize();
        ThemeManager.SetTheme(_settings.Theme);
        _dock.SetDockPlacement(_settings.DockEdge, _settings.DockY);
        _dock.SetSurfaceOpacity(_settings.SurfaceOpacity);
        _dock.SetOrbSizePercent(_settings.OrbSizePercent);
    }

    private void ApplySettings(AppSettings incoming)
    {
        incoming.Normalize();
        var old = _settings;
        _settings = incoming.Clone();
        _settings.Normalize();
        bool ok = true;
        if (old.LaunchOnStartup != _settings.LaunchOnStartup || _settings.LaunchOnStartup)
        {
            ok = StartupManager.Apply(_settings.LaunchOnStartup);
            // Keep the persisted state consistent with the registry if the write was blocked.
            if (!ok) _settings.LaunchOnStartup = old.LaunchOnStartup;
        }
        if (!SettingsStore.Save(_settings))
            ShowErrorToast("设置未能保存", "无法写入设置文件，请检查磁盘空间和权限。");
        ThemeManager.SetTheme(_settings.Theme);
        _dock.SetDockPlacement(_settings.DockEdge, _settings.DockY);
        _dock.SetSurfaceOpacity(_settings.SurfaceOpacity);
        _dock.SetOrbSizePercent(_settings.OrbSizePercent);
        if (!ok)
            ShowErrorToast("无法开机自动启动", "写入系统启动项失败，请检查安全软件是否拦截。");
        Log.Info($"设置已保存：帧率={(_settings.Fps == 0 ? "无上限" : _settings.Fps.ToString())} 分辨率={_settings.ResolutionPreset} 音频={_settings.AudioMode} 编码={_settings.EncoderMode} 画质={_settings.Quality} 倒计时={_settings.CountdownSeconds} 边={_settings.DockEdge} 透明度={1 - _settings.SurfaceOpacity:0%} 悬浮球大小={_settings.OrbSizePercent}% 主题={_settings.Theme} 开机启动={_settings.LaunchOnStartup}");
    }

    private void OnDockPlacementChanged(object? sender, EventArgs e)
    {
        _settings.DockEdge = _dock.DockEdge;
        _settings.DockY = _dock.DockY;
        if (!SettingsStore.Save(_settings)) Log.Warn("悬浮球位置未能写入设置");
        Log.Info($"悬浮球位置：{_settings.DockEdge} Y={_settings.DockY:0.000}");
    }

    private void ShowToast(ToastKind kind, string title, string subtitle)
    {
        try
        {
            var work = GetPreferredWorkArea();
            _toast.ShowToast(kind, title, subtitle, null, null, null, null, null, work);
        }
        catch (Exception ex)
        {
            Log.Error("显示通知失败", ex);
        }
    }

    private void ShowErrorToast(string title, string subtitle) => ShowToast(ToastKind.Error, title, subtitle);

    public void NotifyError(string title, string subtitle)
    {
        if (!_disposed) ShowErrorToast(title, subtitle);
    }

    internal void DebugSetExpanded(bool expanded) => _dock.SetExpanded(expanded, immediate: false);
    internal void DebugSetExpandedImmediate(bool expanded) => _dock.SetExpanded(expanded, immediate: true);
    internal void DebugShowFlyoutOnly() => _dock.DebugShowFlyoutOnly();
    internal void DebugResizeOnly() => _dock.DebugResizeOnly();
    internal void DebugSetSurfaceOpacity(double factor) => _dock.SetSurfaceOpacity(factor);
    internal void DebugSetOrbSize(int percent) => _dock.SetOrbSizePercent(percent);
    internal void DebugSetPlacement(DockSide side, double y) => _dock.SetDockPlacement(side, y);
    internal void DebugHideDock() => _dock.HideDock();
    internal void DebugShowDock() => _dock.ShowDock();
    internal bool DebugSetControlExclusion(bool exclude)
    {
        var control = _recordControl;
        return control != null && control.SetCaptureExclusion(exclude);
    }

    internal string DebugState()
    {
        var session = _session;
        return $"dockVisible={!_dock.IsHidden}; controlVisible={_recordControl?.IsVisible ?? false}; expanded={_dock.IsInExpandedState}; recording={session != null}; paused={session?.IsPaused ?? false}; stopping={_stopping}; busy={_busy}; settingsOpen={_settingsOpen}; edge={_dock.DockEdge}; y={_dock.DockY:0.000}; elapsed={(session != null ? session.ActiveElapsed.TotalSeconds.ToString("0.0") : "-")};";
    }

    internal void DebugSnapshot(string path)
    {
        string full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        using var bmp = ScreenCapture.CaptureBitmap(Native.GetVirtualScreenBounds(), includeCursor: false);
        bmp.Save(full, ImageFormat.Png);
    }

    private static Rectangle GetPreferredWorkArea()
    {
        try
        {
            if (Native.GetCursorPos(out var p))
                return Native.GetMonitorRectanglesFromPoint(new System.Drawing.Point(p.X, p.Y)).Work;
        }
        catch { }
        return Native.GetMonitorRectangles(IntPtr.Zero).Work;
    }

    // ------------------------------- Exit / cleanup -------------------------------

    private async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        _recUiTimer?.Stop();
        try
        {
            try { _settingsWindow?.Close(); } catch { }
            while (_stopping && _session != null) await Task.Delay(40);
            if (_session != null) await StopRecordingAsync();
            await Task.Delay(30);
        }
        catch (Exception ex)
        {
            Log.Error("退出时保存录屏失败", ex);
        }
        CleanupUi();
        try { Application.Current?.Shutdown(0); } catch { }
    }

    public void ShutdownForSessionEnding()
    {
        if (_exiting) return;
        _exiting = true;
        _recUiTimer?.Stop();
        try
        {
            var session = _session;
            _session = null;
            if (session != null)
            {
                _stopping = true;
                try { session.StopAsync().Wait(3200); } catch { }
            }
        }
        catch (Exception ex) { Log.Error("系统注销时保存录屏失败", ex); }
        CleanupUi();
    }

    private void CleanupUi()
    {
#if DEBUG
        try { _testBridge?.Dispose(); } catch { }
#endif
        CloseRecordControl();
        try { _border?.Dispose(); } catch { }
        _border = null;
        try { _hotkeys.Dispose(); } catch { }
        try { _tray.Dispose(); } catch { }
        try { _toast.HideImmediately(); _toast.Close(); } catch { }
        try { _dock.AllowClose(); _dock.Close(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CleanupUi();
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
