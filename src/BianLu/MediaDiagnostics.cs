using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BianLu;

/// <summary>
/// Codec-level self-test that does not read the desktop: synthetic BGRA frames and a sine wave exercise
/// 4K / 90 / 120 fps / VFR video and AAC muxing even when the desktop is locked. It also checks that WASAPI
/// audio capture can start and produce mixed blocks. Invoked with --media-self-test &lt;dir&gt;.
/// </summary>
public static class MediaDiagnostics
{
    private sealed record Case(string Name, int Width, int Height, int NominalFps, int Frames, bool VariableFps, bool Audio);

    public static async Task<int> RunAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var checks = new List<Dictionary<string, object?>>();
        bool allOk = true;
        string? fatal = null;
        try
        {
            var cases = new[]
            {
                new Case("codec_1080p_120fps", 1920, 1080, 120, 120, false, false),
                new Case("codec_4k_30fps", 3840, 2160, 30, 30, false, false),
                new Case("codec_4k_60fps", 3840, 2160, 60, 45, false, false),
                new Case("codec_vfr_720p", 1280, 720, RecordingSession.UnlimitedNominalFps, 90, true, false),
                new Case("codec_1080p_60fps_aac", 1920, 1080, 60, 45, false, true),
            };
            foreach (var c in cases)
                allOk &= await RunCodecCaseAsync(c, outputDirectory, checks);

            // RecordingSession integration with synthetic frames: loop timing, VFR, pause and audio pumping.
            RecordingSession.FrameSourceFactory = (src, w, h, cursor) => new SyntheticGrabber(w, h);
            try
            {
                var syntheticRegion = new System.Drawing.Rectangle(0, 0, 960, 540);
                allOk &= await RunSessionCaseAsync(checks, outputDirectory, "session_unlimited_720p",
                    syntheticRegion, 0, 1, RecordingResolutionPreset.P720, AudioCaptureMode.Off, 1400, 1280, 720, 30, false);
                allOk &= await RunSessionCaseAsync(checks, outputDirectory, "session_1080p_60fps_audio",
                    syntheticRegion, 60, 2, RecordingResolutionPreset.P1080, AudioCaptureMode.System, 1500, 1920, 1080, 25, true);
                allOk &= await RunSessionCaseAsync(checks, outputDirectory, "session_unlimited_720p_audio",
                    syntheticRegion, 0, 1, RecordingResolutionPreset.P720, AudioCaptureMode.System, 1400, 1280, 720, 30, true);
            }
            finally
            {
                RecordingSession.FrameSourceFactory = null;
            }

            // Real WASAPI loopback/capture check with a 48 kHz active clock and no screen dependency.
            var caps = new List<Dictionary<string, object?>>();
            foreach (var (name, mode) in new[] { ("audio_capture_system", AudioCaptureMode.System), ("audio_capture_microphone", AudioCaptureMode.Microphone) })
            {
                var sw = Stopwatch.StartNew();
                AudioRecorder? recorder = null;
                string error = "";
                try
                {
                    recorder = AudioRecorder.TryStart(mode, () => sw.ElapsedTicks, out error);
                    if (recorder != null) await Task.Delay(1300);
                }
                catch (Exception ex) { error = ex.Message; }
                long blocks = 0, sysFrames = 0, micFrames = 0;
                if (recorder != null)
                {
                    recorder.StopAndJoin();
                    while (recorder.TryDequeueBlock(out _)) blocks++;
                    sysFrames = recorder.SystemFramesCaptured;
                    micFrames = recorder.MicrophoneFramesCaptured;
                    error = recorder.ErrorMessage;
                    recorder.Dispose();
                }
                bool ok = mode == AudioCaptureMode.System ? recorder != null && blocks > 20 : true; // microphone is optional hardware
                allOk &= ok;
                checks.Add(new Dictionary<string, object?>
                {
                    ["name"] = name, ["ok"] = ok, ["started"] = recorder != null, ["blocks"] = blocks,
                    ["systemFrames"] = sysFrames, ["microphoneFrames"] = micFrames, ["error"] = error,
                });
                caps.Add(checks[^1]);
            }
        }
        catch (Exception ex)
        {
            fatal = ex.ToString();
            allOk = false;
            Log.Error("媒体自检失败", ex);
        }
        var report = new Dictionary<string, object?>
        {
            ["app"] = "边录 (BianLu)", ["kind"] = "media-self-test", ["timestamp"] = DateTimeOffset.Now.ToString("o"),
            ["allOk"] = allOk, ["fatal"] = fatal, ["checks"] = checks,
        };
        var opts = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(Path.Combine(outputDirectory, "media-result.json"), JsonSerializer.Serialize(report, opts));
        return allOk ? 0 : 1;
    }

    private static async Task<bool> RunSessionCaseAsync(List<Dictionary<string, object?>> checks, string outputDirectory,
        string name, System.Drawing.Rectangle region, int fps, int quality, RecordingResolutionPreset preset,
        AudioCaptureMode audioMode, int durationMs, int expectedWidth, int expectedHeight, double minEffectiveFps, bool requireAudio)
    {
        string path = Path.Combine(outputDirectory, "session_" + name + ".mp4");
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        bool ok = false;
        string? error = null;
        RecordingCompletedEventArgs? result = null;
        long bytes = 0, blocks = 0;
        bool audioRequested = audioMode != AudioCaptureMode.Off;
        try
        {
            var session = new RecordingSession(region, path, fps, quality, includeCursor: false, preset, audioMode);
            await session.StartAsync();
            await Task.Delay(durationMs / 2);
            session.Pause();
            await Task.Delay(280);
            session.Resume();
            await Task.Delay(durationMs / 2);
            result = await session.StopAsync();
            blocks = session.AudioBlocksWritten;
            bytes = File.Exists(path) ? new FileInfo(path).Length : 0;
            bool audioOk = !requireAudio || (result.AudioRecorded && blocks > 0);
            ok = result.Success && bytes > 15_000 && result.OutputWidth == expectedWidth && result.OutputHeight == expectedHeight &&
                 result.EffectiveFps >= minEffectiveFps && audioOk;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("会话集成自检失败：" + name, ex);
        }
        checks.Add(new Dictionary<string, object?>
        {
            ["name"] = name, ["ok"] = ok, ["error"] = error, ["bytes"] = bytes,
            ["effectiveFps"] = result == null ? 0 : Math.Round(result.EffectiveFps, 2),
            ["frames"] = result?.FramesWritten ?? 0, ["durationSeconds"] = result == null ? 0 : Math.Round(result.Duration.TotalSeconds, 3),
            ["outputWidth"] = result?.OutputWidth ?? 0, ["outputHeight"] = result?.OutputHeight ?? 0,
            ["requestedFps"] = fps, ["audioMode"] = audioMode.ToString(),
            ["audioRecorded"] = result?.AudioRecorded ?? false, ["audioSource"] = result?.AudioSourceSummary ?? "",
            ["audioBlocks"] = blocks, ["minExpectedFps"] = minEffectiveFps,
        });
        return ok;
    }

    private sealed class SyntheticGrabber : IFrameGrabber
    {
        private readonly byte[] _frame;
        private int _tick;
        public int Width { get; }
        public int Height { get; }

        public SyntheticGrabber(int width, int height)
        {
            Width = width;
            Height = height;
            _frame = BuildFrame(width, height);
        }

        public void Capture(System.Drawing.Rectangle source, bool includeCursor)
        {
            _tick++;
            PaintMovingSquare(_frame, Width, Height, _tick);
        }

        public void CopyTo(byte[] destination)
        {
            Buffer.BlockCopy(_frame, 0, destination, 0, _frame.Length);
        }

        public void Dispose() { }
    }

    private static async Task<bool> RunCodecCaseAsync(Case c, string outputDirectory, List<Dictionary<string, object?>> checks)
    {
        string path = Path.Combine(outputDirectory, "codec_" + c.Name + ".mp4");
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        var sw = Stopwatch.StartNew();
        string? error = null;
        bool ok = false;
        long bytes = 0;
        long audioBlocks = 0;
        try
        {
            using var writer = Mp4H264Writer.Create(path, c.Width, c.Height, c.NominalFps, 12_000_000, c.Audio, 192_000);
            byte[] frame = BuildFrame(c.Width, c.Height);
            byte[] audio = new byte[AudioRecorder.BlockBytes];
            long pts = 0, audioPts = 0, audioSampleIndex = 0;
            long[] vfrPattern = { 58_000, 66_000, 73_000, 61_000, 82_000 }; // 5.8–8.2 ms: ~122–172 fps
            for (int i = 0; i < c.Frames; i++)
            {
                PaintMovingSquare(frame, c.Width, c.Height, i);
                long duration = c.VariableFps ? vfrPattern[i % vfrPattern.Length] : 10_000_000L / c.NominalFps;
                writer.WriteFrameAt(frame, pts, duration);
                long endPts = pts + duration;
                if (c.Audio)
                {
                    while (audioPts + 213_333 <= endPts)
                    {
                        FillSine(audio, audioSampleIndex);
                        writer.WriteAudio(audio, AudioRecorder.BlockFrames, audioPts);
                        audioSampleIndex += AudioRecorder.BlockFrames;
                        audioPts += 10_000_000L * AudioRecorder.BlockFrames / AudioRecorder.SampleRate;
                        audioBlocks++;
                    }
                }
                pts = endPts;
            }
            writer.Finish();
            bytes = new FileInfo(path).Length;
            ok = bytes > 10_000;
            await Task.CompletedTask;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("媒体自检用例失败：" + c.Name, ex);
        }
        checks.Add(new Dictionary<string, object?>
        {
            ["name"] = c.Name, ["ok"] = ok, ["error"] = error, ["bytes"] = bytes,
            ["width"] = c.Width, ["height"] = c.Height, ["nominalFps"] = c.NominalFps, ["frames"] = c.Frames,
            ["variableDuration"] = c.VariableFps, ["audio"] = c.Audio, ["audioBlocks"] = audioBlocks,
            ["elapsedMs"] = sw.ElapsedMilliseconds,
        });
        Console.WriteLine($"{c.Name}: ok={ok} bytes={bytes} elapsed={sw.ElapsedMilliseconds}ms err={error}");
        return ok;
    }

    private static unsafe byte[] BuildFrame(int w, int h)
    {
        byte[] frame = new byte[checked(w * h * 4)];
        fixed (byte* p0 = frame)
        {
            byte* p = p0;
            for (int y = 0; y < h; y++)
            {
                int gy = y * 255 / Math.Max(1, h - 1);
                for (int x = 0; x < w; x++)
                {
                    int gx = x * 255 / Math.Max(1, w - 1);
                    *p++ = (byte)((gx + gy) / 2);
                    *p++ = (byte)gy;
                    *p++ = (byte)(255 - gx / 2);
                    *p++ = 255;
                }
            }
        }
        return frame;
    }

    private static unsafe void PaintMovingSquare(byte[] frame, int w, int h, int tick)
    {
        int size = Math.Min(180, Math.Min(w, h) / 5);
        int left = (int)((w - size) * (0.5 + 0.45 * Math.Sin(tick * 0.17)));
        int top = (int)((h - size) * (0.5 + 0.4 * Math.Sin(tick * 0.11 + 0.8)));
        fixed (byte* p0 = frame)
        {
            for (int y = 0; y < size; y++)
            {
                int yy = top + y;
                if (yy < 0 || yy >= h) continue;
                byte* p = p0 + ((long)yy * w + left) * 4;
                for (int x = 0; x < size; x++)
                {
                    if (left + x < 0 || left + x >= w) continue;
                    byte t = (byte)(tick * 11 & 0xFF);
                    p[0] = (byte)(80 + t / 2); p[1] = 230; p[2] = 255; p[3] = 255;
                    p += 4;
                }
            }
        }
    }

    private static void FillSine(byte[] pcm, long firstFrame)
    {
        int frames = AudioRecorder.BlockFrames;
        for (int i = 0; i < frames; i++)
        {
            double t = (firstFrame + i) / (double)AudioRecorder.SampleRate;
            short s = (short)(Math.Sin(2 * Math.PI * 440.0 * t) * 9000.0);
            int p = i * 4;
            pcm[p] = (byte)(s & 0xFF); pcm[p + 1] = (byte)((s >> 8) & 0xFF);
            pcm[p + 2] = pcm[p]; pcm[p + 3] = pcm[p + 1];
        }
    }
}
