using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace Universal_x86_Tuning_Utility.SuperResolution.Services;

public sealed class DiagnosticsLog : IDisposable
{
    private const string HeaderLine =
        "seconds,capture_fps,output_fps,panel_hz,generated_fps," +
        "dropped_generated_fps,attempted_generated_per_s," +
        "rejected_presents_per_s,presents_per_s,newest_frame_ms," +
        "gpu_upscale_ms,gpu_generated_ms,gpu_motion_ms,gpu_present_ms," +
        "gpu_load_percent,cpu_capture_copy_ms,cpu_pacing_wait_ms," +
        "cpu_gpu_wait_ms,cpu_pipeline_ms,source_w,source_h," +
        "output_w,output_h,composited,requested_extra_frames,vblank_paced,gpu_generated_samples,gpu_generated_peak_ms," +
        "gpu_full_cycle_samples,gpu_full_cycle_ms";

    private readonly object _sync = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private StreamWriter? _writer;
    private bool _disposed;

    public string? FilePath { get; private set; }

    public static DiagnosticsLog? TryCreate()
    {
        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.LocalApplicationData),
                "UXTU Super Resolution",
                "diagnostics");
            Directory.CreateDirectory(directory);
            PruneOldLogs(directory);
            string path = Path.Combine(
                directory,
                $"session-{DateTime.Now:yyyyMMdd-HHmmss}.csv");
            StreamWriter writer = new(
                path,
                false,
                new UTF8Encoding(false))
            {
                AutoFlush = true
            };
            writer.WriteLine(HeaderLine);
            return new DiagnosticsLog
            {
                _writer = writer,
                FilePath = path
            };
        }
        catch
        {
            return null;
        }
    }

    private static void PruneOldLogs(string directory)
    {
        try
        {
            FileInfo[] existing =
                new DirectoryInfo(directory)
                    .GetFiles("session-*.csv");
            if (existing.Length < 20)
                return;

            foreach (FileInfo file in existing
                         .OrderByDescending(candidate =>
                             candidate.LastWriteTimeUtc)
                         .Skip(19))
            {
                try
                {
                    file.Delete();
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    public void Append(DiagnosticsSample sample)
    {
        if (_disposed)
            return;

        lock (_sync)
        {
            if (_writer is null)
                return;

            try
            {
                _writer.WriteLine(string.Join(
                    ',',
                    Format(_clock.Elapsed.TotalSeconds),
                    Format(sample.CaptureFps),
                    Format(sample.OutputFps),
                    sample.PanelHz.ToString(
                        CultureInfo.InvariantCulture),
                    Format(sample.GeneratedFps),
                    Format(sample.DroppedGeneratedFps),
                    Format(sample.AttemptedGeneratedPerSecond),
                    Format(sample.RejectedPresentsPerSecond),
                    Format(sample.OutputFps),
                    Format(sample.NewestFrameMilliseconds),
                    Format(sample.GpuUpscaleMilliseconds),
                    Format(sample.GpuGeneratedMilliseconds),
                    Format(sample.GpuMotionMilliseconds),
                    Format(sample.GpuPresentMilliseconds),
                    Format(sample.GpuLoadPercent),
                    Format(sample.CaptureCopyMilliseconds),
                    Format(sample.PacingWaitMilliseconds),
                    Format(sample.GpuWaitMilliseconds),
                    Format(sample.PipelineMilliseconds),
                    sample.SourceWidth.ToString(
                        CultureInfo.InvariantCulture),
                    sample.SourceHeight.ToString(
                        CultureInfo.InvariantCulture),
                    sample.OutputWidth.ToString(
                        CultureInfo.InvariantCulture),
                    sample.OutputHeight.ToString(
                        CultureInfo.InvariantCulture),
                    sample.Composited ? "1" : "0",
                    sample.RequestedExtraFrames.ToString(CultureInfo.InvariantCulture),
                    sample.VblankPaced ? "1" : "0",
                    sample.GeneratedSamples.ToString(CultureInfo.InvariantCulture),
                    Format(sample.PeakGeneratedMilliseconds),
                    sample.FullCycleSamples.ToString(CultureInfo.InvariantCulture),
                    Format(sample.FullCycleMilliseconds)));
            }
            catch
            {
            }
        }
    }

    private static string Format(double value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch
            {
            }

            _writer = null;
        }
    }
}

public readonly record struct DiagnosticsSample(
    double CaptureFps,
    double OutputFps,
    int PanelHz,
    double GeneratedFps,
    double DroppedGeneratedFps,
    double AttemptedGeneratedPerSecond,
    double RejectedPresentsPerSecond,
    double NewestFrameMilliseconds,
    double GpuUpscaleMilliseconds,
    double GpuGeneratedMilliseconds,
    double GpuMotionMilliseconds,
    double GpuPresentMilliseconds,
    double GpuLoadPercent,
    double CaptureCopyMilliseconds,
    double PacingWaitMilliseconds,
    double GpuWaitMilliseconds,
    double PipelineMilliseconds,
    int SourceWidth,
    int SourceHeight,
    int OutputWidth,
    int OutputHeight,
    bool Composited,
    int RequestedExtraFrames,
    bool VblankPaced,
    int GeneratedSamples,
    double PeakGeneratedMilliseconds,
    int FullCycleSamples,
    double FullCycleMilliseconds);
