using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

namespace BianLu;

/// <summary>Headless end-to-end check of the same capture and encoding stack used by the UI.</summary>
public static class DiagnosticsRunner
{
    public static async Task<int> RunAsync(string outputDirectory)
    {
        Directory.CreateDirectory(outputDirectory);
        var checks = new List<Dictionary<string, object?>>();
        bool allOk = true;
        string? fatal = null;
        var monitor = Native.GetPrimaryMonitorBounds();
        try
        {
            // 1) Full-screen screenshot
            var sw = Stopwatch.StartNew();
            string fullPath = Path.Combine(outputDirectory, "selftest_full.png");
            using (var bmp = ScreenCapture.CaptureBitmap(monitor, includeCursor: false))
            {
                bmp.Save(fullPath, ImageFormat.Png);
                sw.Stop();
                var stats = AnalyzeBitmap(bmp);
                bool ok = bmp.Width == monitor.Width && bmp.Height == monitor.Height && stats.uniqueSampledColors > 6 && new FileInfo(fullPath).Length > 20_000;
                allOk &= ok;
                checks.Add(new Dictionary<string, object?>
                {
                    ["name"] = "full_screenshot", ["ok"] = ok, ["width"] = bmp.Width, ["height"] = bmp.Height,
                    ["bytes"] = new FileInfo(fullPath).Length, ["elapsedMs"] = sw.ElapsedMilliseconds,
                    ["uniqueColors"] = stats.uniqueSampledColors, ["meanLuma"] = Math.Round(stats.meanLuma, 1),
                });
            }

            // 2) Region screenshot (also tests odd-sized region normalization)
            string regionPath = Path.Combine(outputDirectory, "selftest_region.png");
            var region = new Rectangle(monitor.X + monitor.Width / 5, monitor.Y + monitor.Height / 5, Math.Min(801, monitor.Width / 2), Math.Min(451, monitor.Height / 2));
            using (var bmp = ScreenCapture.CaptureBitmap(region, includeCursor: false))
            {
                bmp.Save(regionPath, ImageFormat.Png);
                bool ok = bmp.Width == region.Width && bmp.Height == region.Height && new FileInfo(regionPath).Length > 8_000;
                allOk &= ok;
                checks.Add(new Dictionary<string, object?>
                {
                    ["name"] = "region_screenshot", ["ok"] = ok, ["width"] = bmp.Width, ["height"] = bmp.Height,
                    ["bytes"] = new FileInfo(regionPath).Length,
                });
            }

            // 3) Full-HD style real-time recording for ~4 seconds at 30 fps
            string videoPath = Path.Combine(outputDirectory, "selftest_full.mp4");
            var session = new RecordingSession(monitor, videoPath, 30, 2, includeCursor: true);
            var start = Stopwatch.StartNew();
            await session.StartAsync();
            double readyMs = start.Elapsed.TotalMilliseconds;
            await Task.Delay(4200);
            var result = await session.StopAsync();
            long videoSize = File.Exists(videoPath) ? new FileInfo(videoPath).Length : 0;
            bool videoOk = result.Success && videoSize > 50_000 && result.Duration.TotalSeconds >= 3.6 &&
                           result.Duration.TotalSeconds <= 5.5 && result.FramesWritten >= 90 && result.EffectiveFps >= 20;
            allOk &= videoOk;
            checks.Add(new Dictionary<string, object?>
            {
                ["name"] = "fullscreen_recording", ["ok"] = videoOk, ["width"] = session.SourceRect.Width,
                ["height"] = session.SourceRect.Height, ["fps"] = session.Fps, ["bitrate"] = session.Bitrate,
                ["success"] = result.Success, ["error"] = result.Error, ["bytes"] = videoSize,
                ["durationSeconds"] = Math.Round(result.Duration.TotalSeconds, 3), ["frames"] = result.FramesWritten,
                ["effectiveFps"] = Math.Round(result.EffectiveFps, 2), ["skippedSlots"] = session.OverdueSlotsSkipped,
                ["startupMs"] = Math.Round(readyMs, 1), ["captureBackend"] = session.CaptureBackend,
            });
            Console.WriteLine($"Recording result: success={result.Success} duration={result.Duration.TotalSeconds:0.00}s frames={result.FramesWritten} fps={result.EffectiveFps:0.0} bytes={videoSize} err={result.Error}");

            // 4) Small-region recording with pause / resume, verifying that paused time is excluded
            string pausePath = Path.Combine(outputDirectory, "selftest_pause.mp4");
            var small = new Rectangle(monitor.X + 60, monitor.Y + 60, 640, 360);
            var pauseSession = new RecordingSession(small, pausePath, 24, 1, includeCursor: false);
            await pauseSession.StartAsync();
            await Task.Delay(1200);
            pauseSession.Pause();
            await Task.Delay(250);
            var frozenA = pauseSession.ActiveElapsed;
            await Task.Delay(800);
            var frozenB = pauseSession.ActiveElapsed;
            bool frozenOk = Math.Abs((frozenB - frozenA).TotalMilliseconds) < 120;
            pauseSession.Resume();
            await Task.Delay(1100);
            var pausedResult = await pauseSession.StopAsync();
            long pauseSize = File.Exists(pausePath) ? new FileInfo(pausePath).Length : 0;
            bool pauseOk = pausedResult.Success && pauseSize > 10_000 && frozenOk &&
                           pausedResult.Duration.TotalSeconds >= 1.8 && pausedResult.Duration.TotalSeconds <= 3.5 &&
                           pausedResult.FramesWritten >= 35;
            allOk &= pauseOk;
            checks.Add(new Dictionary<string, object?>
            {
                ["name"] = "pause_resume_recording", ["ok"] = pauseOk, ["success"] = pausedResult.Success,
                ["error"] = pausedResult.Error, ["bytes"] = pauseSize,
                ["durationSeconds"] = Math.Round(pausedResult.Duration.TotalSeconds, 3),
                ["frames"] = pausedResult.FramesWritten, ["effectiveFps"] = Math.Round(pausedResult.EffectiveFps, 2),
                ["clockFrozenMs"] = Math.Round((frozenB - frozenA).TotalMilliseconds, 1),
                ["captureBackend"] = pauseSession.CaptureBackend,
            });

            // 5) System-sound audio recording (WASAPI loopback + AAC muxing)
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "audio_system", small, 30, 1,
                RecordingResolutionPreset.Original, AudioCaptureMode.System, 2200, 640, 360, 20, requireAudio: true);

            // 6) Resolution presets and additional frame rates
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_720p_30", monitor, 30, 1,
                RecordingResolutionPreset.P720, AudioCaptureMode.Off, 1200, 1280, 720, 18);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_720p_60", monitor, 60, 1,
                RecordingResolutionPreset.P720, AudioCaptureMode.Off, 1100, 1280, 720, 18);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_720p_90", monitor, 90, 1,
                RecordingResolutionPreset.P720, AudioCaptureMode.Off, 1100, 1280, 720, 18);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_720p_120", monitor, 120, 1,
                RecordingResolutionPreset.P720, AudioCaptureMode.Off, 1100, 1280, 720, 18);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_1080p_60", monitor, 60, 2,
                RecordingResolutionPreset.P1080, AudioCaptureMode.Off, 1200, 1920, 1080, 18);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_1080p_90", monitor, 90, 1,
                RecordingResolutionPreset.P1080, AudioCaptureMode.Off, 1100, 1920, 1080, 15);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_1080p_120", monitor, 120, 1,
                RecordingResolutionPreset.P1080, AudioCaptureMode.Off, 1100, 1920, 1080, 15);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_4k_30", monitor, 30, 1,
                RecordingResolutionPreset.Uhd4K, AudioCaptureMode.Off, 1300, 3840, 2160, 8);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_4k_60", monitor, 60, 1,
                RecordingResolutionPreset.Uhd4K, AudioCaptureMode.Off, 1100, 3840, 2160, 4);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_4k_90", monitor, 90, 1,
                RecordingResolutionPreset.Uhd4K, AudioCaptureMode.Off, 1100, 3840, 2160, 4);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "preset_4k_120", monitor, 120, 1,
                RecordingResolutionPreset.Uhd4K, AudioCaptureMode.Off, 1100, 3840, 2160, 4);
            var unlimitedRegion = new Rectangle(monitor.X + 100, monitor.Y + 100, 960, 540);
            allOk &= await AddRecordingCaseAsync(checks, outputDirectory, "fps_unlimited_720p", unlimitedRegion, 0, 1,
                RecordingResolutionPreset.P720, AudioCaptureMode.Off, 1200, 1280, 720, 35);
        }
        catch (Exception ex)
        {
            fatal = ex.ToString();
            allOk = false;
            Log.Error("自检失败", ex);
        }

        var report = new Dictionary<string, object?>
        {
            ["app"] = "边录 (BianLu)", ["version"] = "1.0.0", ["timestamp"] = DateTimeOffset.Now.ToString("o"),
            ["os"] = RuntimeInformation.OSDescription, ["monitor"] = $"{monitor.Width}x{monitor.Height}",
            ["allOk"] = allOk, ["fatal"] = fatal, ["checks"] = checks,
        };
        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        File.WriteAllText(Path.Combine(outputDirectory, "result.json"), JsonSerializer.Serialize(report, options));
        return allOk ? 0 : 1;
    }

    private static async Task<bool> AddRecordingCaseAsync(List<Dictionary<string, object?>> checks, string outputDirectory,
        string name, Rectangle region, int fps, int quality, RecordingResolutionPreset preset, AudioCaptureMode audioMode,
        int durationMs, int expectedWidth, int expectedHeight, double minEffectiveFps, bool requireAudio = false)
    {
        string path = Path.Combine(outputDirectory, "selftest_" + name + ".mp4");
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        var session = new RecordingSession(region, path, fps, quality, includeCursor: false, preset, audioMode);
        RecordingCompletedEventArgs result;
        double readyMs;
        try
        {
            var start = Stopwatch.StartNew();
            await session.StartAsync();
            readyMs = start.Elapsed.TotalMilliseconds;
            await Task.Delay(durationMs);
            result = await session.StopAsync();
        }
        catch (Exception ex)
        {
            checks.Add(new Dictionary<string, object?>
            {
                ["name"] = name, ["ok"] = false, ["success"] = false, ["error"] = ex.Message,
                ["requestedFps"] = fps, ["outputWidth"] = expectedWidth, ["outputHeight"] = expectedHeight,
                ["audioMode"] = audioMode.ToString(),
            });
            return false;
        }
        long bytes = File.Exists(path) ? new FileInfo(path).Length : 0;
        bool audioOk = !requireAudio || (result.AudioRecorded && session.AudioBlocksWritten > 0);
        bool ok = result.Success && bytes > 15_000 &&
                  result.OutputWidth == expectedWidth && result.OutputHeight == expectedHeight &&
                  result.Duration.TotalSeconds >= durationMs / 1000.0 * 0.55 &&
                  result.EffectiveFps >= minEffectiveFps && audioOk;
        checks.Add(new Dictionary<string, object?>
        {
            ["name"] = name, ["ok"] = ok, ["success"] = result.Success, ["error"] = result.Error,
            ["bytes"] = bytes, ["durationSeconds"] = Math.Round(result.Duration.TotalSeconds, 3),
            ["frames"] = result.FramesWritten, ["effectiveFps"] = Math.Round(result.EffectiveFps, 2),
            ["requestedFps"] = fps, ["nominalFps"] = session.NominalFps, ["minExpectedFps"] = minEffectiveFps,
            ["outputWidth"] = result.OutputWidth, ["outputHeight"] = result.OutputHeight,
            ["captureWidth"] = session.SourceRect.Width, ["captureHeight"] = session.SourceRect.Height,
            ["preset"] = preset.ToString(), ["bitrate"] = session.Bitrate,
            ["audioMode"] = audioMode.ToString(), ["audioRecorded"] = result.AudioRecorded,
            ["audioSource"] = result.AudioSourceSummary, ["audioBlocks"] = session.AudioBlocksWritten,
            ["skippedSlots"] = session.OverdueSlotsSkipped, ["startupMs"] = Math.Round(readyMs, 1),
            ["captureMsPerFrame"] = Math.Round(TicksToMs(session.CaptureTicks) / Math.Max(1, session.SamplesWritten), 2),
            ["copyMsPerFrame"] = Math.Round(TicksToMs(session.CopyTicks) / Math.Max(1, session.SamplesWritten), 2),
            ["encodeMsPerFrame"] = Math.Round(TicksToMs(session.EncodeTicks) / Math.Max(1, session.SamplesWritten), 2),
            ["avgWaitMsPerFrame"] = Math.Round(TicksToMs(session.WaitTicks) / Math.Max(1, session.SamplesWritten), 2),
        });
        Console.WriteLine($"{name}: ok={ok} fps={result.EffectiveFps:0.0} frames={result.FramesWritten} " +
                          $"out={result.OutputWidth}x{result.OutputHeight} audio={result.AudioRecorded} err={result.Error}");
        return ok;
    }

    private static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    private static (int uniqueSampledColors, double meanLuma) AnalyzeBitmap(Bitmap bmp)
    {
        var colors = new HashSet<int>();
        double sum = 0;
        long count = 0;
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            byte[] row = new byte[data.Stride];
            for (int y = 0; y < bmp.Height; y += 31)
            {
                Marshal.Copy(data.Scan0 + y * data.Stride, row, 0, row.Length);
                for (int x = 0; x < bmp.Width; x += 37)
                {
                    int p = x * 4;
                    int b = row[p], g = row[p + 1], r = row[p + 2];
                    colors.Add((r << 16) | (g << 8) | b);
                    sum += 0.2126 * r + 0.7152 * g + 0.0722 * b;
                    count++;
                }
            }
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return (colors.Count, count > 0 ? sum / count : 0);
    }
}
