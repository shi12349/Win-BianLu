using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace BianLu;

public static class RecordingQuality
{
    public static string DisplayName(int quality) => quality switch { 0 => "流畅", 1 => "标准", _ => "高清" };

    public static int ComputeBitrate(int width, int height, int fps, int quality)
    {
        double factor = quality switch { 0 => 0.075, 1 => 0.115, _ => 0.16 };
        double raw = width * (double)height * fps * factor;
        raw = Math.Clamp(raw, 1_500_000, 120_000_000);
        return (int)(Math.Round(raw / 100_000.0) * 100_000);
    }
}

/// <summary>
/// Records a screen rectangle on a dedicated MTA thread. Video timestamps are driven by an active-time clock
/// so pauses never insert frozen time. At a locked frame rate the loop captures at that cadence and lets the
/// duration of the previous sample cover any overload gap; with Fps == 0 it captures as fast as possible and
/// writes variable-duration samples. Optional WASAPI audio is mixed to 48 kHz stereo and encoded as AAC.
/// </summary>
public sealed class RecordingSession
{
    /// <summary>Nominal encoder frame rate for unlimited (VFR) mode; actual samples may be shorter or longer.</summary>
    public const int UnlimitedNominalFps = 120;

    /// <summary>Test seam used by MediaDiagnostics to supply synthetic frames instead of reading the desktop.</summary>
    internal static Func<Rectangle, int, int, bool, IFrameGrabber>? FrameSourceFactory;

    private readonly object _sync = new();
    private readonly ManualResetEventSlim _gate = new(true);
    private readonly TaskCompletionSource<bool> _startedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<RecordingCompletedEventArgs> _completedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Thread? _thread;
    private bool _started;
    private bool _paused;
    private bool _stopRequested;
    private long _activeAccumulatedTicks;
    private long _activeStartTimestamp;
    private bool _clockRunning;
    private long _samplesWritten;
    private long _overdueSlotsSkipped;
    private long _audioBlocksWritten;
    private long _audioBlocksDropped;
    private long _audioPts100ns;
    private long _captureTicks, _copyTicks, _encodeTicks, _waitTicks;
    private bool _audioRecorded;
    private string _audioSourceSummary = "";
    private string _encoderBackend = "";
    private readonly string _captureBackend = "gdi";

    public Rectangle RequestedRect { get; }
    public Rectangle SourceRect { get; }
    public string OutputPath { get; }
    /// <summary>0 = unlimited, otherwise the locked target rate.</summary>
    public int Fps { get; }
    public int NominalFps { get; }
    public int Quality { get; }
    public RecordingResolutionPreset ResolutionPreset { get; }
    public AudioCaptureMode AudioMode { get; }
    public VideoEncoderMode EncoderMode { get; }
    public int OutputWidth { get; }
    public int OutputHeight { get; }
    public int Bitrate { get; }
    public int AudioBitrate { get; }
    public bool IncludeCursor { get; }
    public bool IsStarted { get { lock (_sync) return _started; } }
    public bool IsPaused { get { lock (_sync) return _paused; } }
    public bool IsStopping { get { lock (_sync) return _stopRequested; } }
    public bool AudioRecorded => _audioRecorded;
    public string AudioSourceSummary => _audioSourceSummary;
    public string EncoderBackend => _encoderBackend;
    public long AudioBlocksWritten => Interlocked.Read(ref _audioBlocksWritten);
    public long SamplesWritten => Interlocked.Read(ref _samplesWritten);
    public long OverdueSlotsSkipped => Interlocked.Read(ref _overdueSlotsSkipped);
    public long CaptureTicks => Interlocked.Read(ref _captureTicks);
    public long CopyTicks => Interlocked.Read(ref _copyTicks);
    public long EncodeTicks => Interlocked.Read(ref _encodeTicks);
    public long WaitTicks => Interlocked.Read(ref _waitTicks);
    public string CaptureBackend => _captureBackend;
    public Task<RecordingCompletedEventArgs> Completion => _completedTcs.Task;

    public TimeSpan ActiveElapsed
    {
        get
        {
            lock (_sync)
            {
                long ticks = ActiveTicksLocked();
                return TimeSpan.FromTicks((long)(ticks * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));
            }
        }
    }

    public RecordingSession(Rectangle rect, string outputPath, int fps, int quality, bool includeCursor,
        RecordingResolutionPreset resolutionPreset = RecordingResolutionPreset.Original,
        AudioCaptureMode audioMode = AudioCaptureMode.Off, VideoEncoderMode encoderMode = VideoEncoderMode.Smart)
    {
        if (rect.Width < 16 || rect.Height < 16) throw new ArgumentException("录制区域太小", nameof(rect));
        if (fps < 0 || fps > 240) throw new ArgumentOutOfRangeException(nameof(fps), "帧率必须在 0–240 之间");
        RequestedRect = rect;
        int evenW = rect.Width & ~1;
        int evenH = rect.Height & ~1;
        if (evenW < 16 || evenH < 16) throw new ArgumentException("录制区域太小", nameof(rect));
        SourceRect = new Rectangle(rect.X, rect.Y, evenW, evenH);
        OutputPath = outputPath ?? throw new ArgumentNullException(nameof(outputPath));
        Fps = fps;
        NominalFps = fps == 0 ? UnlimitedNominalFps : fps;
        Quality = Math.Clamp(quality, 0, 2);
        ResolutionPreset = resolutionPreset;
        AudioMode = audioMode;
        EncoderMode = encoderMode;
        IncludeCursor = includeCursor;
        var outSize = RecordingResolution.OutputSize(new Size(evenW, evenH), resolutionPreset);
        OutputWidth = Math.Max(16, outSize.Width & ~1);
        OutputHeight = Math.Max(16, outSize.Height & ~1);
        int rateForBitrate = fps == 0 ? 90 : fps;
        Bitrate = RecordingQuality.ComputeBitrate(OutputWidth, OutputHeight, rateForBitrate, Quality);
        AudioBitrate = Quality == 0 ? 128_000 : Quality == 1 ? 160_000 : 192_000;
    }

    private bool PreferHardwareForThisRecording()
    {
        if (EncoderMode == VideoEncoderMode.Cpu) return false;
        // Smart and GPU both prefer a hardware encoder whenever it can be initialized. This keeps CPU load low
        // for every resolution/mode (the GPU path internally caps the nominal container rate at 60 FPS to keep
        // the AMD encoder stable at 4K120/unlimited). If initialization fails we automatically fall back to CPU.
        return true;
    }

    public Task StartAsync()
    {
        lock (_sync)
        {
            if (_thread != null) throw new InvalidOperationException("录制已经启动");
            _thread = new Thread(RecordingThreadMain)
            {
                IsBackground = true,
                Name = "BianLu.Recording",
            };
            _thread.SetApartmentState(ApartmentState.MTA);
            _thread.Start();
        }
        return _startedTcs.Task;
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (!_started || _paused || _stopRequested) return;
            AccumulateLocked();
            _paused = true;
            _gate.Reset();
        }
    }

    public void Resume()
    {
        lock (_sync)
        {
            if (!_started || !_paused || _stopRequested) return;
            _activeStartTimestamp = Stopwatch.GetTimestamp();
            _clockRunning = true;
            _paused = false;
            _gate.Set();
        }
    }

    public Task<RecordingCompletedEventArgs> StopAsync()
    {
        lock (_sync)
        {
            if (!_stopRequested)
            {
                if (_started) AccumulateLocked();
                _stopRequested = true;
                _gate.Set();
            }
        }
        return _completedTcs.Task;
    }

    private long ActiveTicksLocked()
    {
        return _activeAccumulatedTicks + (_clockRunning ? Stopwatch.GetTimestamp() - _activeStartTimestamp : 0);
    }

    private void AccumulateLocked()
    {
        if (!_clockRunning) return;
        long now = Stopwatch.GetTimestamp();
        _activeAccumulatedTicks += now - _activeStartTimestamp;
        _clockRunning = false;
    }

    private long GetActiveTicks()
    {
        lock (_sync) return ActiveTicksLocked();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private void RecordingThreadMain()
    {
        bool comInitialized = false;
        bool timerPeriodSet = false;
        Mp4H264Writer? writer = null;
        IFrameGrabber? grabber = null;
        AudioRecorder? audio = null;
        bool audioDrained = false;
        bool success = false;
        string? error = null;

        try
        {
            int coHr = CoInitializeEx(IntPtr.Zero, 0x0); // COINIT_MULTITHREADED
            comInitialized = coHr >= 0;
            try { timerPeriodSet = TimeBeginPeriod(1) == 0; } catch { }

            if (AudioMode != AudioCaptureMode.Off)
            {
                try
                {
                    audio = AudioRecorder.TryStart(AudioMode, GetActiveTicks, out string audioError);
                    if (audio == null) Log.Warn("音频录制不可用，仅录制画面：" + audioError);
                }
                catch (Exception ex)
                {
                    Log.Warn("音频录制初始化异常，仅录制画面：" + ex.Message);
                    audio = null;
                }
            }
            _audioRecorded = audio != null;
            _audioSourceSummary = audio?.SourceSummary ?? "";
            bool hardwareUsed = false;
            bool hardwareRequested = PreferHardwareForThisRecording();
            int writerNominalFps = NominalFps;
            if (hardwareRequested)
            {
                // The AMD hardware encoder is unstable when asked for >60 FPS at high resolution. Capping the
                // container's nominal rate at 60 (while real sample timestamps still track the live clock) works
                // for all GPU modes including 4K120/unlimited and also prevents bitrate oversizing.
                writerNominalFps = Math.Min(NominalFps, 60);
                try
                {
                    writer = Mp4H264Writer.Create(OutputPath, OutputWidth, OutputHeight, writerNominalFps, Bitrate,
                        enableAudio: audio != null, audioBitrate: AudioBitrate, useHardware: true);
                    hardwareUsed = true;
                }
                catch (Exception hwEx)
                {
                    Log.Warn("GPU 硬件编码器初始化失败，回退 CPU 编码：" + hwEx.Message);
                    TryDelete(OutputPath);
                    writer = null;
                    writerNominalFps = NominalFps;
                }
            }
            if (writer == null)
            {
                try
                {
                    writer = Mp4H264Writer.Create(OutputPath, OutputWidth, OutputHeight, writerNominalFps, Bitrate,
                        enableAudio: audio != null, audioBitrate: AudioBitrate, useHardware: false);
                }
                catch (Exception ex) when (audio != null)
                {
                    Log.Warn("带音频的 MP4 编码器初始化失败，改为仅录制画面：" + ex.Message);
                    try { audio.Dispose(); } catch { }
                    audio = null;
                    _audioRecorded = false;
                    _audioSourceSummary = "";
                    TryDelete(OutputPath);
                    writer = Mp4H264Writer.Create(OutputPath, OutputWidth, OutputHeight, writerNominalFps, Bitrate,
                        useHardware: false);
                }
            }
            _encoderBackend = hardwareUsed ? "gpu" : "cpu";
            Log.Info($"视频编码器：{(_encoderBackend == "gpu" ? "GPU 硬件" : "CPU 软件")}（模式={EncoderMode}，封装标称帧率={writerNominalFps}）");

            byte[] frameA = new byte[checked(OutputWidth * OutputHeight * 4)];
            byte[] frameB = new byte[checked(OutputWidth * OutputHeight * 4)];
            grabber = FrameSourceFactory?.Invoke(SourceRect, OutputWidth, OutputHeight, IncludeCursor)
                      ?? new FrameGrabber(OutputWidth, OutputHeight, qualityDownscale: Fps > 0 && Fps <= 30);
            grabber.Capture(SourceRect, IncludeCursor);
            grabber.CopyTo(frameA);

            lock (_sync)
            {
                _started = true;
                if (!_stopRequested)
                {
                    _activeStartTimestamp = Stopwatch.GetTimestamp();
                    _clockRunning = true;
                }
            }
            _startedTcs.TrySetResult(true);

            if (!IsStopping)
                RunCaptureLoop(writer, grabber, frameA, frameB, audio);

            Log.Info($"录制循环结束：已写帧={SamplesWritten}，活动时长={ActiveElapsed.TotalSeconds:0.00}s，音频队列={audio?.QueuedBlocks ?? 0}");
            if (audio != null)
            {
                var finalAudio = audio;
                long stopWatch = Stopwatch.GetTimestamp();
                audio.StopAndJoin();
                Log.Info($"音频采集已停止：{EllapsedMs(stopWatch)}ms，剩余音频块={finalAudio.QueuedBlocks}");
                long drainWatch = Stopwatch.GetTimestamp();
                DrainAudio(writer, finalAudio);
                Log.Info($"音频排空完成：{EllapsedMs(drainWatch)}ms，AAC块={AudioBlocksWritten}");
                audioDrained = true;
                Log.Info($"音频统计：{finalAudio.SourceSummary}，系统采样帧={finalAudio.SystemFramesCaptured}，麦克风采样帧={finalAudio.MicrophoneFramesCaptured}，AAC块={AudioBlocksWritten}，过载丢弃={Interlocked.Read(ref _audioBlocksDropped)}");
            }

            long finishWatch = Stopwatch.GetTimestamp();
            Log.Info($"开始完成 MP4 写入：路径={OutputPath}");
            writer.Finish();
            Log.Info($"MP4 写入完成：{EllapsedMs(finishWatch)}ms，大小={(File.Exists(OutputPath) ? new FileInfo(OutputPath).Length : 0)}");
            success = true;
        }
        catch (Exception ex) when (!_started)
        {
            error = ex.Message;
            Log.Error("录屏编码器初始化失败", ex);
            _startedTcs.TrySetException(new InvalidOperationException("无法启动视频编码器：" + ex.Message, ex));
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("录屏过程中断", ex);
        }
        finally
        {
            if (audio != null)
            {
                try
                {
                    audio.StopAndJoin();
                    if (!audioDrained && writer != null && _started) DrainAudio(writer, audio);
                }
                catch { }
                try { audio.Dispose(); } catch { }
            }
            try { grabber?.Dispose(); } catch { }
            try { writer?.Dispose(); } catch { }
            if (comInitialized)
            {
                try { CoUninitialize(); } catch { }
            }
            if (timerPeriodSet)
            {
                try { TimeEndPeriod(1); } catch { }
            }
            lock (_sync)
            {
                AccumulateLocked();
                _stopRequested = true;
                _paused = false;
                _gate.Set();
            }
            if (!success) TryDelete(OutputPath);
            var duration = ActiveElapsed;
            long samples = SamplesWritten;
            bool hadAudio = audio != null && AudioBlocksWritten > 0;
            var completed = new RecordingCompletedEventArgs
            {
                Success = success && samples > 0,
                OutputPath = OutputPath,
                Error = error ?? (samples == 0 && success ? "没有采集到任何画面" : null),
                Duration = duration,
                FramesWritten = samples,
                EffectiveFps = duration.TotalSeconds > 0.01 ? samples / duration.TotalSeconds : 0,
                OutputWidth = OutputWidth,
                OutputHeight = OutputHeight,
                RequestedFps = Fps,
                AudioRecorded = hadAudio,
                AudioSourceSummary = hadAudio ? _audioSourceSummary : "",
                EncoderBackend = _encoderBackend,
            };
            _completedTcs.TrySetResult(completed);
        }
    }

    private void RunCaptureLoop(Mp4H264Writer writer, IFrameGrabber grabber, byte[] bufferA, byte[] bufferB, AudioRecorder? audio)
    {
        bool unlimited = Fps == 0;
        double ticksPerFrame = unlimited ? 0 : (double)Stopwatch.Frequency / Fps;
        long nextCaptureSlot = 0;
        byte[] previous = bufferB, current = bufferA;
        bool hasPrevious = false;
        long previousPts = 0;
        long lastDuration = 0;

        while (true)
        {
            if (IsStopping) break;
            _gate.Wait();
            if (IsStopping) break;
            if (IsPaused) continue;

            long pts;
            if (!unlimited)
            {
                long targetTicks = (long)Math.Ceiling(nextCaptureSlot * ticksPerFrame);
                long waitStart = Stopwatch.GetTimestamp();
                while (!IsStopping && !IsPaused && GetActiveTicks() < targetTicks)
                {
                    long remaining = targetTicks - GetActiveTicks();
                    if (remaining <= 0) break;
                    double remainMs = remaining * 1000.0 / Stopwatch.Frequency;
                    if (remainMs > 1.2)
                    {
                        PumpAudio(writer, audio);
                        Thread.Sleep(1);
                    }
                    else
                    {
                        Thread.SpinWait(60);
                    }
                }
                Interlocked.Add(ref _waitTicks, Stopwatch.GetTimestamp() - waitStart);
                if (IsStopping) break;
                if (IsPaused) continue;

                long activeNow = GetActiveTicks();
                long dueSlot = (long)Math.Floor(activeNow / ticksPerFrame);
                long captureSlot = Math.Max(nextCaptureSlot, dueSlot);
                if (captureSlot > nextCaptureSlot)
                    Interlocked.Add(ref _overdueSlotsSkipped, captureSlot - nextCaptureSlot);
                pts = captureSlot * 10_000_000L / Fps;
                nextCaptureSlot = captureSlot + 1;
            }
            else
            {
                pts = 0;
            }

            long opStart = Stopwatch.GetTimestamp();
            grabber.Capture(SourceRect, IncludeCursor);
            long opMid = Stopwatch.GetTimestamp();
            grabber.CopyTo(current);
            long opMid2 = Stopwatch.GetTimestamp();
            Interlocked.Add(ref _captureTicks, opMid - opStart);
            Interlocked.Add(ref _copyTicks, opMid2 - opMid);

            if (unlimited)
            {
                long activeAfterCapture = GetActiveTicks();
                pts = (long)Math.Round(activeAfterCapture * 10_000_000.0 / Stopwatch.Frequency);
                if (hasPrevious && pts <= previousPts) pts = previousPts + 1;
            }

            if (hasPrevious)
            {
                long duration = pts - previousPts;
                if (duration < 1) duration = 1;
                long encodeStart = Stopwatch.GetTimestamp();
                writer.WriteFrameAt(previous, previousPts, duration);
                long encodeDone = Stopwatch.GetTimestamp();
                Interlocked.Add(ref _encodeTicks, encodeDone - encodeStart);
                Interlocked.Increment(ref _samplesWritten);
                lastDuration = duration;
            }

            (previous, current) = (current, previous);
            hasPrevious = true;
            previousPts = pts;
            PumpAudio(writer, audio);
        }

        if (hasPrevious)
        {
            long fallback = unlimited ? 10_000_000L / Math.Max(1, NominalFps) : 10_000_000L / Fps;
            long encodeStart = Stopwatch.GetTimestamp();
            writer.WriteFrameAt(previous, previousPts, lastDuration > 0 ? lastDuration : fallback);
            Interlocked.Add(ref _encodeTicks, Stopwatch.GetTimestamp() - encodeStart);
            Interlocked.Increment(ref _samplesWritten);
            PumpAudio(writer, audio);
        }
    }

    private static long EllapsedMs(long startTicks) => (long)((Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);
    private static long EllapsedMs(long startTicks, long endTicks) => (long)((endTicks - startTicks) * 1000.0 / Stopwatch.Frequency);

    // SinkWriter throttles WriteSample until the encoder/muxer catches up. Draining the entire audio queue in a
    // tight loop lets audio production outrun consumption under a heavy 4K/high-FPS video load, so the loop never
    // gets back to feeding video. Bound the backlog and the work per call; skipped blocks still advance the audio
    // clock so audio/video stay in sync (an audible gap occurs only when the machine cannot encode in real time).
    private const int MaxAudioBacklogBlocks = 8;
    private const int MaxAudioWritesPerPump = 3;
    private const int MaxAudioWritesOnDrain = 4;

    private void PumpAudio(Mp4H264Writer writer, AudioRecorder? audio, bool drain = false)
    {
        if (audio == null) return;
        int keep = drain ? MaxAudioWritesOnDrain : MaxAudioBacklogBlocks;
        while (audio.QueuedBlocks > keep && audio.TryDequeueBlock(out _))
        {
            AdvanceAudioPtsForOneBlock();
            Interlocked.Increment(ref _audioBlocksDropped);
        }
        int limit = drain ? MaxAudioWritesOnDrain : MaxAudioWritesPerPump;
        int blocks = 0;
        while (blocks < limit && (drain || !IsStopping) && audio.TryDequeueBlock(out byte[]? block) && block != null)
        {
            writer.WriteAudio(block, AudioRecorder.BlockFrames, Interlocked.Read(ref _audioPts100ns));
            AdvanceAudioPtsForOneBlock();
            Interlocked.Increment(ref _audioBlocksWritten);
            blocks++;
        }
    }

    private void AdvanceAudioPtsForOneBlock()
        => Interlocked.Add(ref _audioPts100ns, 10_000_000L * AudioRecorder.BlockFrames / AudioRecorder.SampleRate);

    private void DrainAudio(Mp4H264Writer writer, AudioRecorder audio)
    {
        PumpAudio(writer, audio, drain: true);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint uPeriod);
}
