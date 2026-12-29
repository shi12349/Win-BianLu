using System;
using System.IO;
using System.Runtime.InteropServices;

namespace BianLu;

/// <summary>
/// Small wrapper around Windows Media Foundation's SinkWriter that encodes BGRA frames into an H.264 / MP4 file.
/// The wrapper deliberately avoids inheritance between COM interfaces: COM vtables are flattened and every
/// interface declares the full IMFAttributes prefix it needs.
/// </summary>
internal sealed class Mp4H264Writer : IDisposable
{
    private static readonly Guid MF_MT_MAJOR_TYPE = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MF_MT_SUBTYPE = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MF_MT_AVG_BITRATE = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MF_MT_INTERLACE_MODE = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MF_MT_FRAME_SIZE = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MF_MT_FRAME_RATE = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MF_MT_PIXEL_ASPECT_RATIO = new("c6376a1e-8d74-4027-b9b2-6daff1cbb6f0");
    private static readonly Guid MF_MT_DEFAULT_STRIDE = new("644b4e48-1e02-4516-b0eb-c01ca9d49ac6");
    private static readonly Guid MF_MT_MPEG2_PROFILE = new("ad76a80b-2d5c-4e0b-b375-64e520137036");
    private static readonly Guid MF_MT_AUDIO_NUM_CHANNELS = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid MF_MT_AUDIO_SAMPLES_PER_SECOND = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid MF_MT_AUDIO_AVG_BYTES_PER_SECOND = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    private static readonly Guid MF_MT_AUDIO_BLOCK_ALIGNMENT = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid MF_MT_AUDIO_BITS_PER_SAMPLE = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION = new("7632f0e6-9538-4d61-acda-ea29c8c14456");
    private static readonly Guid MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS = new("a634a91c-822b-41b9-a494-4de4643612b0");
    private static readonly Guid MFMediaType_Video = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_H264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFVideoFormat_RGB32 = new("00000016-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFMediaType_Audio = new("73647561-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_PCM = new("00000001-0000-0010-8000-00AA00389B71");
    private static readonly Guid MFAudioFormat_AAC = new("00001610-0000-0010-8000-00AA00389B71");

    public const int AudioSampleRate = 48000;
    public const int AudioChannels = 2;

    private IMFSinkWriter? _writer;
    private IMFMediaType? _outType;
    private IMFMediaType? _inType;
    private IMFMediaType? _audioOutType;
    private IMFMediaType? _audioInType;
    private uint _streamIndex;
    private uint _audioStreamIndex;
    private bool _mfStarted;
    private bool _begun;
    private bool _finalized;
    private bool _disposed;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private readonly int _bufferSize;
    private readonly bool _audioEnabled;
    private readonly int _audioBitrate;
    private readonly bool _useHardware;

    public int Width => _width;
    public int Height => _height;

    private Mp4H264Writer(int width, int height, int fps, int bitrate, bool audioEnabled, int audioBitrate, bool useHardware)
    {
        _width = width;
        _height = height;
        _fps = fps;
        _bufferSize = checked(width * height * 4);
        _audioEnabled = audioEnabled;
        _audioBitrate = audioBitrate;
        _useHardware = useHardware;
    }

    public static Mp4H264Writer Create(string outputPath, int width, int height, int fps, int bitrate,
        bool enableAudio = false, int audioBitrate = 192_000, bool useHardware = false)
    {
        if (width < 16 || height < 16) throw new ArgumentException("录制区域太小");
        if (width > 16384 || height > 16384) throw new ArgumentException("录制区域过大");
        if (fps < 1 || fps > 1000) throw new ArgumentOutOfRangeException(nameof(fps));
        // H.264 4:2:0 encoders require even dimensions.
        width &= ~1;
        height &= ~1;
        if (width < 16 || height < 16) throw new ArgumentException("录制区域太小");
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var writer = new Mp4H264Writer(width, height, fps, bitrate, enableAudio, audioBitrate, useHardware);
        try
        {
            writer.Initialize(outputPath, Math.Max(500_000, bitrate));
            return writer;
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private void Initialize(string outputPath, int bitrate)
    {
        Check(MFStartup(0x00020070, 0), "初始化媒体组件");
        _mfStarted = true;
        if (_useHardware)
        {
            IMFAttributes? attributes = null;
            try
            {
                Check(MFCreateAttributes(out attributes, 1), "创建编码器属性");
                Check(attributes.SetUINT32(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, 1), "启用硬件编码器");
                Check(MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, attributes, out var hwWriter), "创建 GPU MP4 编码器");
                _writer = hwWriter;
            }
            finally
            {
                ReleaseCom(ref attributes);
            }
        }
        else
        {
            Check(MFCreateSinkWriterFromURL(outputPath, IntPtr.Zero, null, out var swWriter), "创建 MP4 编码器");
            _writer = swWriter;
        }

        Check(MFCreateMediaType(out var outType), "创建输出媒体类型");
        _outType = outType;
        Set(outType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
        Set(outType, MF_MT_SUBTYPE, MFVideoFormat_H264);
        SetU32(outType, MF_MT_AVG_BITRATE, (uint)bitrate);
        SetU32(outType, MF_MT_INTERLACE_MODE, 2);
        SetU64(outType, MF_MT_FRAME_SIZE, Pack(_width, _height));
        SetU64(outType, MF_MT_FRAME_RATE, Pack(_fps, 1));
        SetU64(outType, MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
        SetU32(outType, MF_MT_MPEG2_PROFILE, 100); // High profile
        Check(_writer.AddStream(outType, out _streamIndex), "添加视频流");

        Check(MFCreateMediaType(out var inType), "创建输入媒体类型");
        _inType = inType;
        Set(inType, MF_MT_MAJOR_TYPE, MFMediaType_Video);
        Set(inType, MF_MT_SUBTYPE, MFVideoFormat_RGB32);
        SetU32(inType, MF_MT_INTERLACE_MODE, 2);
        SetU64(inType, MF_MT_FRAME_SIZE, Pack(_width, _height));
        SetU64(inType, MF_MT_FRAME_RATE, Pack(_fps, 1));
        SetU64(inType, MF_MT_PIXEL_ASPECT_RATIO, Pack(1, 1));
        SetU32(inType, MF_MT_DEFAULT_STRIDE, (uint)(_width * 4));
        Check(_writer.SetInputMediaType(_streamIndex, inType, IntPtr.Zero), "设置输入视频格式");
        if (_audioEnabled) InitializeAudio();
        Check(_writer.BeginWriting(), "启动编码器");
        _begun = true;
    }

    private void InitializeAudio()
    {
        Check(MFCreateMediaType(out var aout), "创建音频输出类型");
        _audioOutType = aout;
        Set(aout, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        Set(aout, MF_MT_SUBTYPE, MFAudioFormat_AAC);
        SetU32(aout, MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        SetU32(aout, MF_MT_AUDIO_SAMPLES_PER_SECOND, AudioSampleRate);
        SetU32(aout, MF_MT_AUDIO_NUM_CHANNELS, AudioChannels);
        SetU32(aout, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, (uint)(_audioBitrate / 8));
        SetU32(aout, MF_MT_AAC_AUDIO_PROFILE_LEVEL_INDICATION, 0x29); // AAC-LC
        Check(_writer!.AddStream(aout, out _audioStreamIndex), "添加 AAC 音频流");

        Check(MFCreateMediaType(out var ain), "创建音频输入类型");
        _audioInType = ain;
        Set(ain, MF_MT_MAJOR_TYPE, MFMediaType_Audio);
        Set(ain, MF_MT_SUBTYPE, MFAudioFormat_PCM);
        SetU32(ain, MF_MT_AUDIO_BITS_PER_SAMPLE, 16);
        SetU32(ain, MF_MT_AUDIO_SAMPLES_PER_SECOND, AudioSampleRate);
        SetU32(ain, MF_MT_AUDIO_NUM_CHANNELS, AudioChannels);
        SetU32(ain, MF_MT_AUDIO_BLOCK_ALIGNMENT, AudioChannels * 2);
        SetU32(ain, MF_MT_AUDIO_AVG_BYTES_PER_SECOND, AudioSampleRate * AudioChannels * 2);
        Check(_writer!.SetInputMediaType(_audioStreamIndex, ain, IntPtr.Zero), "设置 PCM 音频输入格式");
    }

    /// <summary>Writes one BGRA frame (top-down, tightly packed) at the specified sample slot.</summary>
    public unsafe void WriteFrame(byte[] bgra, long sampleSlot)
    {
        long frameTicks = 10_000_000L / _fps;
        WriteFrameAt(bgra, sampleSlot * 10_000_000L / _fps, frameTicks);
    }

    /// <summary>Writes one BGRA frame with an explicit 100ns timestamp and duration (variable frame rate).</summary>
    public unsafe void WriteFrameAt(byte[] bgra, long pts100ns, long duration100ns)
    {
        if (bgra == null) throw new ArgumentNullException(nameof(bgra));
        fixed (byte* p = bgra)
        {
            WriteFrameAt((IntPtr)p, bgra.Length, pts100ns, duration100ns);
        }
    }

    /// <summary>Writes one BGRA frame with an explicit 100ns timestamp and duration.</summary>
    public unsafe void WriteFrameAt(IntPtr bgra, int byteLength, long pts100ns, long duration100ns)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Mp4H264Writer));
        if (!_begun || _finalized || _writer == null) throw new InvalidOperationException("编码器尚未就绪");
        if (bgra == IntPtr.Zero) throw new ArgumentNullException(nameof(bgra));
        if (byteLength < _bufferSize) throw new ArgumentException("视频帧缓冲区尺寸不足", nameof(byteLength));

        Check(MFCreateMemoryBuffer((uint)_bufferSize, out var buffer), "分配视频缓冲区");
        IMFSample? sample = null;
        try
        {
            Check(buffer.Lock(out IntPtr dest, out _, out _), "锁定视频缓冲区");
            try
            {
                Buffer.MemoryCopy((void*)bgra, (void*)dest, _bufferSize, _bufferSize);
            }
            finally
            {
                Check(buffer.Unlock(), "解锁视频缓冲区");
            }
            Check(buffer.SetCurrentLength((uint)_bufferSize), "设置缓冲区长度");
            Check(MFCreateSample(out sample), "创建视频采样");
            Check(sample.AddBuffer(buffer), "添加视频缓冲区");

            Check(sample.SetSampleTime(pts100ns), "设置采样时间");
            Check(sample.SetSampleDuration(Math.Max(1, duration100ns)), "设置采样时长");
            Check(_writer.WriteSample(_streamIndex, sample), "写入视频帧");
        }
        finally
        {
            if (sample != null) Marshal.ReleaseComObject(sample);
            Marshal.ReleaseComObject(buffer);
        }
    }

    /// <summary>Writes 16-bit little-endian interleaved stereo PCM as an AAC sample.</summary>
    public unsafe void WriteAudio(byte[] pcm16, int frameCount, long pts100ns)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(Mp4H264Writer));
        if (!_begun || _finalized || _writer == null) throw new InvalidOperationException("编码器尚未就绪");
        if (!_audioEnabled) return;
        if (pcm16 == null) throw new ArgumentNullException(nameof(pcm16));
        if (frameCount <= 0) return;
        int bytes = checked(frameCount * AudioChannels * 2);
        if (pcm16.Length < bytes) throw new ArgumentException("音频帧缓冲区尺寸不足", nameof(pcm16));
        Check(MFCreateMemoryBuffer((uint)bytes, out var buffer), "分配音频缓冲区");
        IMFSample? sample = null;
        try
        {
            Check(buffer.Lock(out IntPtr dest, out _, out _), "锁定音频缓冲区");
            try
            {
                Marshal.Copy(pcm16, 0, dest, bytes);
            }
            finally
            {
                Check(buffer.Unlock(), "解锁音频缓冲区");
            }
            Check(buffer.SetCurrentLength((uint)bytes), "设置音频缓冲区长度");
            Check(MFCreateSample(out sample), "创建音频采样");
            Check(sample.AddBuffer(buffer), "添加音频缓冲区");
            Check(sample.SetSampleTime(pts100ns), "设置音频采样时间");
            long duration = Math.Max(1, (long)Math.Round(frameCount * 10_000_000.0 / AudioSampleRate));
            Check(sample.SetSampleDuration(duration), "设置音频采样时长");
            Check(_writer.WriteSample(_audioStreamIndex, sample), "写入音频帧");
        }
        finally
        {
            if (sample != null) Marshal.ReleaseComObject(sample);
            Marshal.ReleaseComObject(buffer);
        }
    }

    public void Finish()
    {
        if (_disposed) return;
        if (!_begun || _finalized || _writer == null) return;
        Check(_writer.Finalize(), "完成视频文件写入");
        _finalized = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseCom(ref _writer);
        ReleaseCom(ref _outType);
        ReleaseCom(ref _inType);
        ReleaseCom(ref _audioOutType);
        ReleaseCom(ref _audioInType);
        if (_mfStarted)
        {
            try { MFShutdown(); } catch { }
            _mfStarted = false;
        }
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

    private static void Set(IMFMediaType a, Guid key, Guid value) => Check(a.SetGUID(key, value), "设置媒体属性");
    private static void SetU32(IMFMediaType a, Guid key, uint value) => Check(a.SetUINT32(key, value), "设置媒体属性");
    private static void SetU64(IMFMediaType a, Guid key, ulong value) => Check(a.SetUINT64(key, value), "设置媒体属性");
    private static ulong Pack(long hi, long lo) => ((ulong)hi << 32) | (uint)lo;

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMediaType(out IMFMediaType type);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateSample(out IMFSample sample);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateMemoryBuffer(uint size, out IMFMediaBuffer buffer);

    [DllImport("mfplat.dll", ExactSpelling = true)]
    private static extern int MFCreateAttributes(out IMFAttributes attributes, uint initialSize);

    [DllImport("mfreadwrite.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MFCreateSinkWriterFromURL(
        [MarshalAs(UnmanagedType.LPWStr)] string url, IntPtr byteStream,
        [MarshalAs(UnmanagedType.Interface)] IMFAttributes? attributes, out IMFSinkWriter writer);

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(in Guid key, IntPtr value);
        [PreserveSig] int GetItemType(in Guid key, out uint type);
        [PreserveSig] int CompareItem(in Guid key, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [PreserveSig] int Compare(IMFAttributes theirs, uint matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [PreserveSig] int GetUINT32(in Guid key, out uint value);
        [PreserveSig] int GetUINT64(in Guid key, out ulong value);
        [PreserveSig] int GetDouble(in Guid key, out double value);
        [PreserveSig] int GetGUID(in Guid key, out Guid value);
        [PreserveSig] int GetStringLength(in Guid key, out uint length);
        [PreserveSig] int GetString(in Guid key, IntPtr value, uint size, out uint length);
        [PreserveSig] int GetAllocatedString(in Guid key, out IntPtr value, out uint length);
        [PreserveSig] int GetBlobSize(in Guid key, out uint size);
        [PreserveSig] int GetBlob(in Guid key, IntPtr buf, uint size, out uint blobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid key, out IntPtr buf, out uint size);
        [PreserveSig] int GetUnknown(in Guid key, in Guid riid, out IntPtr value);
        [PreserveSig] int SetItem(in Guid key, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid key);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid key, uint value);
        [PreserveSig] int SetUINT64(in Guid key, ulong value);
        [PreserveSig] int SetDouble(in Guid key, double value);
        [PreserveSig] int SetGUID(in Guid key, in Guid value);
        [PreserveSig] int SetString(in Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
        [PreserveSig] int SetBlob(in Guid key, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] buf, uint size);
        [PreserveSig] int SetUnknown(in Guid key, [MarshalAs(UnmanagedType.IUnknown)] object value);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
        [PreserveSig] int CopyAllItems(IMFAttributes dest);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    private interface IMFMediaType
    {
        [PreserveSig] int GetItem(in Guid key, IntPtr value);
        [PreserveSig] int GetItemType(in Guid key, out uint type);
        [PreserveSig] int CompareItem(in Guid key, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [PreserveSig] int Compare(IMFAttributes theirs, uint matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [PreserveSig] int GetUINT32(in Guid key, out uint value);
        [PreserveSig] int GetUINT64(in Guid key, out ulong value);
        [PreserveSig] int GetDouble(in Guid key, out double value);
        [PreserveSig] int GetGUID(in Guid key, out Guid value);
        [PreserveSig] int GetStringLength(in Guid key, out uint length);
        [PreserveSig] int GetString(in Guid key, IntPtr value, uint size, out uint length);
        [PreserveSig] int GetAllocatedString(in Guid key, out IntPtr value, out uint length);
        [PreserveSig] int GetBlobSize(in Guid key, out uint size);
        [PreserveSig] int GetBlob(in Guid key, IntPtr buf, uint size, out uint blobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid key, out IntPtr buf, out uint size);
        [PreserveSig] int GetUnknown(in Guid key, in Guid riid, out IntPtr value);
        [PreserveSig] int SetItem(in Guid key, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid key);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid key, uint value);
        [PreserveSig] int SetUINT64(in Guid key, ulong value);
        [PreserveSig] int SetDouble(in Guid key, double value);
        [PreserveSig] int SetGUID(in Guid key, in Guid value);
        [PreserveSig] int SetString(in Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
        [PreserveSig] int SetBlob(in Guid key, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] buf, uint size);
        [PreserveSig] int SetUnknown(in Guid key, [MarshalAs(UnmanagedType.IUnknown)] object value);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
        [PreserveSig] int CopyAllItems(IMFAttributes dest);
        [PreserveSig] int GetMajorType(out Guid majorType);
        [PreserveSig] int IsCompressedFormat([MarshalAs(UnmanagedType.Bool)] out bool compressed);
        [PreserveSig] int IsEqual(IMFMediaType other, out uint flags);
        [PreserveSig] int GetRepresentation(Guid rep, out IntPtr value);
        [PreserveSig] int FreeRepresentation(Guid rep, IntPtr value);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out IntPtr buffer, out uint maxLength, out uint currentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint length);
        [PreserveSig] int SetCurrentLength(uint length);
        [PreserveSig] int GetMaxLength(out uint length);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    private interface IMFSample
    {
        [PreserveSig] int GetItem(in Guid key, IntPtr value);
        [PreserveSig] int GetItemType(in Guid key, out uint type);
        [PreserveSig] int CompareItem(in Guid key, IntPtr value, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [PreserveSig] int Compare(IMFAttributes theirs, uint matchType, [MarshalAs(UnmanagedType.Bool)] out bool result);
        [PreserveSig] int GetUINT32(in Guid key, out uint value);
        [PreserveSig] int GetUINT64(in Guid key, out ulong value);
        [PreserveSig] int GetDouble(in Guid key, out double value);
        [PreserveSig] int GetGUID(in Guid key, out Guid value);
        [PreserveSig] int GetStringLength(in Guid key, out uint length);
        [PreserveSig] int GetString(in Guid key, IntPtr value, uint size, out uint length);
        [PreserveSig] int GetAllocatedString(in Guid key, out IntPtr value, out uint length);
        [PreserveSig] int GetBlobSize(in Guid key, out uint size);
        [PreserveSig] int GetBlob(in Guid key, IntPtr buf, uint size, out uint blobSize);
        [PreserveSig] int GetAllocatedBlob(in Guid key, out IntPtr buf, out uint size);
        [PreserveSig] int GetUnknown(in Guid key, in Guid riid, out IntPtr value);
        [PreserveSig] int SetItem(in Guid key, IntPtr value);
        [PreserveSig] int DeleteItem(in Guid key);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(in Guid key, uint value);
        [PreserveSig] int SetUINT64(in Guid key, ulong value);
        [PreserveSig] int SetDouble(in Guid key, double value);
        [PreserveSig] int SetGUID(in Guid key, in Guid value);
        [PreserveSig] int SetString(in Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
        [PreserveSig] int SetBlob(in Guid key, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] buf, uint size);
        [PreserveSig] int SetUnknown(in Guid key, [MarshalAs(UnmanagedType.IUnknown)] object value);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetItemByIndex(uint index, out Guid key, IntPtr value);
        [PreserveSig] int CopyAllItems(IMFAttributes dest);
        [PreserveSig] int GetSampleFlags(out uint flags);
        [PreserveSig] int SetSampleFlags(uint flags);
        [PreserveSig] int GetSampleTime(out long time);
        [PreserveSig] int SetSampleTime(long time);
        [PreserveSig] int GetSampleDuration(out long duration);
        [PreserveSig] int SetSampleDuration(long duration);
        [PreserveSig] int GetBufferCount(out uint count);
        [PreserveSig] int GetBufferByIndex(uint index, out IMFMediaBuffer buffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer buffer);
        [PreserveSig] int RemoveBufferByIndex(uint index);
        [PreserveSig] int RemoveAllBuffers();
        [PreserveSig] int GetTotalLength(out uint length);
        [PreserveSig] int CopyToBuffer(IMFMediaBuffer buffer);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d")]
    private interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType target, out uint index);
        [PreserveSig] int SetInputMediaType(uint index, IMFMediaType input, IntPtr parameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint index, IMFSample sample);
        [PreserveSig] int SendStreamTick(uint index, long time);
        [PreserveSig] int PlaceMarker(uint index, IntPtr context);
        [PreserveSig] int NotifyEndOfSegment(uint index);
        [PreserveSig] int Flush(uint index);
        [PreserveSig] int Finalize();
        [PreserveSig] int GetServiceForStream(uint index, in Guid service, in Guid riid, out IntPtr obj);
        [PreserveSig] int GetStatistics(uint index, IntPtr stats);
    }
}
