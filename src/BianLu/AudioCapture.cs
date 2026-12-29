using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace BianLu;

/// <summary>
/// Captures system playback (WASAPI loopback), microphone, or both, mixes them to 48 kHz stereo PCM16
/// and exposes fixed 1024-frame blocks for the AAC encoder. Audio production follows the recording
/// session's active-time clock, so pauses exclude audio and silence is emitted while the active clock runs.
/// </summary>
public sealed class AudioRecorder : IDisposable
{
    public const int SampleRate = 48000;
    public const int Channels = 2;
    public const int BlockFrames = 1024;
    public const int BlockBytes = BlockFrames * Channels * 2;

    private readonly AudioCaptureMode _mode;
    private readonly Func<long> _activeTicks;
    private readonly Thread _thread;
    private readonly Queue<byte[]> _blocks = new();
    private readonly object _blocksLock = new();
    private readonly object _readyLock = new();
    private bool _readyDone, _readyOk;
    private string _error = "";
    private string _sourceSummary = "";
    private volatile bool _stop;
    private volatile bool _disposed;
    private long _systemFrames, _micFrames, _blocksProduced;
    private static readonly long MaxQueuedBlocks = 700;

    public string SourceSummary => _sourceSummary;
    public string ErrorMessage => _error;
    public long SystemFramesCaptured => Interlocked.Read(ref _systemFrames);
    public long MicrophoneFramesCaptured => Interlocked.Read(ref _micFrames);
    public long BlocksProduced => Interlocked.Read(ref _blocksProduced);

    private AudioRecorder(AudioCaptureMode mode, Func<long> activeTicks)
    {
        _mode = mode;
        _activeTicks = activeTicks;
        _thread = new Thread(ThreadMain) { IsBackground = true, Name = "BianLu.Audio" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    public static AudioRecorder? TryStart(AudioCaptureMode mode, Func<long> activeTicks, out string error)
    {
        error = "";
        if (mode == AudioCaptureMode.Off) return null;
        var recorder = new AudioRecorder(mode, activeTicks);
        recorder._thread.Start();
        lock (recorder._readyLock)
        {
            if (!recorder._readyDone) Monitor.Wait(recorder._readyLock, 3000);
            if (!recorder._readyDone || !recorder._readyOk)
            {
                error = string.IsNullOrWhiteSpace(recorder._error) ? "音频设备初始化超时" : recorder._error;
                recorder.Dispose();
                return null;
            }
        }
        return recorder;
    }

    private void SignalReady(bool ok, string? error = null)
    {
        lock (_readyLock)
        {
            if (_readyDone) return;
            _readyOk = ok;
            if (error != null) _error = error;
            _readyDone = true;
            Monitor.PulseAll(_readyLock);
        }
    }

    private void ThreadMain()
    {
        bool comInitialized = false;
        WasapiSource? system = null, mic = null;
        try
        {
            int coHr = CoInitializeEx(IntPtr.Zero, 0);
            comInitialized = coHr >= 0;
            if ((_mode & AudioCaptureMode.System) != 0)
            {
                try
                {
                    system = new WasapiSource(loopback: true);
                    system.Start();
                    Log.Info("音频：系统声音采集已启动（" + system.FormatSummary + "）");
                }
                catch (Exception ex)
                {
                    Log.Warn("系统声音采集不可用：" + ex.Message);
                    system?.Dispose();
                    system = null;
                }
            }
            if ((_mode & AudioCaptureMode.Microphone) != 0)
            {
                try
                {
                    mic = new WasapiSource(loopback: false);
                    mic.Start();
                    Log.Info("音频：麦克风采集已启动（" + mic.FormatSummary + "）");
                }
                catch (Exception ex)
                {
                    Log.Warn("麦克风采集不可用：" + ex.Message);
                    mic?.Dispose();
                    mic = null;
                }
            }
            if (system == null && mic == null)
            {
                SignalReady(false, "没有可用的音频输入（" + _mode + "）");
                return;
            }
            var parts = new List<string>();
            if (system != null) parts.Add("系统声音");
            if (mic != null) parts.Add("麦克风");
            _sourceSummary = string.Join(" + ", parts);
            SignalReady(true);

            RunMixLoop(system, mic);
        }
        catch (Exception ex)
        {
            Log.Error("音频采集线程异常", ex);
            SignalReady(false, ex.Message);
        }
        finally
        {
            try { system?.Dispose(); } catch { }
            try { mic?.Dispose(); } catch { }
            SignalReady(false, "音频采集线程已结束");
            if (comInitialized)
            {
                try { CoUninitialize(); } catch { }
            }
        }
    }

    private void RunMixLoop(WasapiSource? system, WasapiSource? mic)
    {
        long producedFrames = 0;
        long lastTargetFrames = 0;
        long lastProgressTick = Environment.TickCount64;
        float[] mix = new float[BlockFrames * Channels];
        byte[] pcm = new byte[BlockBytes];
        bool both = system != null && mic != null;
        float gain = both ? 0.80f : 1.0f;

        while (!_stop)
        {
            try
            {
                system?.Poll();
                mic?.Poll();
                long activeTicks = _activeTicks();
                long targetFrames = (long)(activeTicks * (double)SampleRate / Stopwatch.Frequency);
                if (targetFrames > lastTargetFrames)
                {
                    lastTargetFrames = targetFrames;
                    lastProgressTick = Environment.TickCount64;
                }
                bool pausedOrStalled = Environment.TickCount64 - lastProgressTick > 65;
                if (pausedOrStalled)
                {
                    // Pause: throw away audio captured during the pause so it never leaks into the resumed timeline.
                    system?.DiscardPending();
                    mic?.DiscardPending();
                }

                int producedThisTick = 0;
                while (!_stop && producedFrames + BlockFrames <= targetFrames && producedThisTick < 8)
                {
                    MixOneBlock(system, mic, both, gain, mix, pcm);
                    EnqueueBlock(pcm);
                    producedFrames += BlockFrames;
                    producedThisTick++;
                }
                if (targetFrames - producedFrames > SampleRate * 3)
                {
                    // Video loop was stalled for a long time; skip ahead instead of emitting a huge burst.
                    producedFrames = targetFrames;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("音频采集中断：" + ex.Message);
                break;
            }
            Thread.Sleep(2);
        }
    }

    private void MixOneBlock(WasapiSource? system, WasapiSource? mic, bool both, float gain, float[] mix, byte[] pcm)
    {
        long sysFrames = 0, micFrames = 0;
        int p = 0;
        for (int i = 0; i < BlockFrames; i++)
        {
            float l = 0, r = 0;
            if (system != null)
            {
                if (system.TryReadFrame(out float sl, out float sr)) { l += sl; r += sr; sysFrames++; }
            }
            if (mic != null)
            {
                if (mic.TryReadFrame(out float ml, out float mr)) { l += ml; r += mr; micFrames++; }
            }
            if (both) { l *= gain; r *= gain; }
            l = Math.Clamp(l, -1f, 1f);
            r = Math.Clamp(r, -1f, 1f);
            short ls = (short)Math.Round(l * 32767f);
            short rs = (short)Math.Round(r * 32767f);
            pcm[p++] = (byte)(ls & 0xFF);
            pcm[p++] = (byte)((ls >> 8) & 0xFF);
            pcm[p++] = (byte)(rs & 0xFF);
            pcm[p++] = (byte)((rs >> 8) & 0xFF);
        }
        if (sysFrames > 0) Interlocked.Add(ref _systemFrames, sysFrames);
        if (micFrames > 0) Interlocked.Add(ref _micFrames, micFrames);
    }

    private void EnqueueBlock(byte[] pcm)
    {
        byte[] copy = new byte[BlockBytes];
        Buffer.BlockCopy(pcm, 0, copy, 0, BlockBytes);
        lock (_blocksLock)
        {
            while (_blocks.Count >= MaxQueuedBlocks) _blocks.Dequeue();
            _blocks.Enqueue(copy);
        }
        Interlocked.Increment(ref _blocksProduced);
    }

    /// <summary>Dequeues the next complete 1024-frame PCM16 block for the encoder.</summary>
    public bool TryDequeueBlock(out byte[]? block)
    {
        lock (_blocksLock)
        {
            if (_blocks.Count > 0) { block = _blocks.Dequeue(); return true; }
        }
        block = null;
        return false;
    }

    public int QueuedBlocks
    {
        get { lock (_blocksLock) return _blocks.Count; }
    }

    /// <summary>Stops the capture thread and release audio device handles; already produced blocks stay queued.</summary>
    public void StopAndJoin()
    {
        _stop = true;
        try
        {
            if (_thread.IsAlive) _thread.Join(1200);
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAndJoin();
        lock (_blocksLock) _blocks.Clear();
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();
}

/// <summary>One WASAPI shared-mode capture client (render-loopback or microphone), converted to 48 kHz stereo float.</summary>
internal sealed class WasapiSource : IDisposable
{
    private const int AUDCLNT_SHAREMODE_SHARED = 0;
    private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    private const int CLSCTX_ALL = 23;

    private readonly bool _loopback;
    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _device;
    private IAudioClient? _client;
    private IAudioCaptureClient? _capture;
    private bool _started;
    private int _inRate, _inChannels, _inBits, _blockAlign;
    private bool _isFloat;
    private readonly List<float> _rawL = new(), _rawR = new();
    private double _resamplePos;
    private readonly Queue<float> _out = new();

    public string FormatSummary { get; private set; } = "";

    public WasapiSource(bool loopback)
    {
        _loopback = loopback;
    }

    public void Start()
    {
        Type? t = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"));
        if (t == null) throw new InvalidOperationException("WASAPI 设备枚举器不可用");
        _enumerator = (IMMDeviceEnumerator)Activator.CreateInstance(t)!;
        Check(_enumerator.GetDefaultAudioEndpoint(_loopback ? 0 : 1, 0, out _device), _loopback ? "获取默认播放设备" : "获取默认麦克风");
        if (_device == null) throw new InvalidOperationException("没有默认音频设备");
        Guid iid = typeof(IAudioClient).GUID;
        Check(_device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out _client), "激活音频客户端");
        if (_client == null) throw new InvalidOperationException("无法激活音频客户端");

        Check(_client.GetMixFormat(out IntPtr pFormat), "读取音频混音格式");
        if (pFormat == IntPtr.Zero) throw new InvalidOperationException("无法获取音频混音格式");
        try
        {
            ParseFormat(pFormat);
            uint flags = _loopback ? AUDCLNT_STREAMFLAGS_LOOPBACK : 0;
            // 100 ms shared buffer gives the polling mixer plenty of slack.
            Check(_client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 1_000_000, 0, pFormat, IntPtr.Zero), "初始化音频采集");
        }
        finally
        {
            CoTaskMemFree(pFormat);
        }

        Guid iidCapture = typeof(IAudioCaptureClient).GUID;
        Check(_client.GetService(ref iidCapture, out _capture), "获取音频采集客户端");
        if (_capture == null) throw new InvalidOperationException("无法获取音频采集客户端");
        Check(_client.Start(), "启动音频采集");
        _started = true;
        FormatSummary = $"{_inRate} Hz · {_inChannels} 声道 · {(_isFloat ? "float" : "pcm")}{_inBits}";
    }

    private unsafe void ParseFormat(IntPtr ptr)
    {
        ushort tag = *(ushort*)ptr;
        _inChannels = *(ushort*)(ptr + 2);
        _inRate = *(int*)(ptr + 4);
        _blockAlign = *(ushort*)(ptr + 12);
        _inBits = *(ushort*)(ptr + 14);
        ushort cbSize = *(ushort*)(ptr + 16);
        _isFloat = tag == 3;
        if (tag == 0xFFFE && cbSize >= 22)
        {
            // WAVEFORMATEXTENSIBLE: SubFormat GUID starts at offset 24; first two bytes are the format tag.
            ushort subTag = *(ushort*)(ptr + 24);
            if (subTag == 3) _isFloat = true;
            else if (subTag == 1) _isFloat = false;
        }
        if (_inChannels < 1 || _inRate < 8000 || _blockAlign < 1 || _inBits <= 0)
            throw new InvalidOperationException("音频设备返回了不支持的格式");
    }

    public unsafe void Poll()
    {
        if (_capture == null) return;
        Check(_capture.GetNextPacketSize(out uint packetFrames), "读取音频包大小");
        while (packetFrames > 0)
        {
            Check(_capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _), "读取音频数据");
            try
            {
                if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0 || data == IntPtr.Zero)
                {
                    for (int i = 0; i < frames; i++) { _rawL.Add(0f); _rawR.Add(0f); }
                }
                else
                {
                    AppendPacket(data, (int)frames);
                }
            }
            finally
            {
                Check(_capture.ReleaseBuffer(frames), "释放音频缓冲");
            }
            Check(_capture.GetNextPacketSize(out packetFrames), "读取下一个音频包大小");
        }
        ProduceResampled();
    }

    private unsafe void AppendPacket(IntPtr data, int frames)
    {
        int bytesPerSample = (_inBits + 7) / 8;
        if (bytesPerSample <= 0) return;
        int stride = Math.Max(_blockAlign, _inChannels * bytesPerSample);
        for (int f = 0; f < frames; f++)
        {
            IntPtr frame = data + f * stride;
            float l = ReadSample(frame, bytesPerSample);
            float r = _inChannels >= 2 ? ReadSample(frame + bytesPerSample, bytesPerSample) : l;
            _rawL.Add(l);
            _rawR.Add(r);
        }
    }

    private unsafe float ReadSample(IntPtr p, int bytesPerSample)
    {
        if (_isFloat && _inBits == 32) return *(float*)p;
        if (_inBits == 16) return *(short*)p / 32768f;
        if (_inBits == 24)
        {
            byte* b = (byte*)p;
            int v = b[0] | (b[1] << 8) | (b[2] << 16);
            if ((v & 0x800000) != 0) v |= ~0xFFFFFF;
            return v / 8388608f;
        }
        if (_inBits == 32) return *(int*)p / 2147483648f;
        if (_inBits == 8) return (*(byte*)p - 128) / 128f;
        return 0f;
    }

    private void ProduceResampled()
    {
        double ratio = _inRate / (double)AudioRecorder.SampleRate;
        int available = _rawL.Count;
        while (_resamplePos + 1.0 < available)
        {
            int i = (int)_resamplePos;
            float frac = (float)(_resamplePos - i);
            float l = _rawL[i] + (_rawL[i + 1] - _rawL[i]) * frac;
            float r = _rawR[i] + (_rawR[i + 1] - _rawR[i]) * frac;
            _out.Enqueue(l);
            _out.Enqueue(r);
            _resamplePos += ratio;
        }
        int consume = (int)Math.Floor(_resamplePos);
        if (consume > 0)
        {
            if (consume >= _rawL.Count)
            {
                int keep = Math.Max(0, _rawL.Count - 1);
                consume = Math.Min(consume, keep);
            }
            if (consume > 0)
            {
                _rawL.RemoveRange(0, consume);
                _rawR.RemoveRange(0, consume);
                _resamplePos -= consume;
            }
        }
        // Guard against pathological queue growth (e.g. disabled clock or a stalled reader).
        int maxSamples = AudioRecorder.SampleRate * 4 * AudioRecorder.Channels;
        while (_out.Count > maxSamples) _out.Dequeue();
    }

    public bool TryReadFrame(out float left, out float right)
    {
        if (_out.Count >= 2)
        {
            left = _out.Dequeue();
            right = _out.Dequeue();
            return true;
        }
        left = right = 0f;
        return false;
    }

    public void DiscardPending()
    {
        _out.Clear();
        _rawL.Clear();
        _rawR.Clear();
        _resamplePos = 0;
    }

    public void Dispose()
    {
        if (_client != null && _started)
        {
            try { _client.Stop(); } catch { }
            _started = false;
        }
        ReleaseCom(ref _capture);
        ReleaseCom(ref _client);
        ReleaseCom(ref _device);
        ReleaseCom(ref _enumerator);
    }

    private static void ReleaseCom<T>(ref T? value) where T : class
    {
        if (value == null) return;
        try { if (Marshal.IsComObject(value)) Marshal.ReleaseComObject(value); } catch { }
        value = null;
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"{what}失败 (0x{hr:X8})", hr);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoTaskMemFree(IntPtr pv);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, uint stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.Interface)] out IAudioClient? client);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
        [PreserveSig] int GetId(out IntPtr id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out IAudioCaptureClient? service);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint framesToRead, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint framesRead);
        [PreserveSig] int GetNextPacketSize(out uint framesInNextPacket);
    }
}
