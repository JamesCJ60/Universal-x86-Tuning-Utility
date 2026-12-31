namespace Universal_x86_Tuning_Utility.SuperResolution.Models;

public sealed record WindowTarget(
    nint Handle,
    int ProcessId,
    string ProcessName,
    string Title)
{
    public string DisplayName => $"{Title}   {ProcessName}";
}

public readonly record struct MonitorDescriptor(
    nint Handle,
    NativeRect Bounds,
    NativeRect WorkArea,
    string DeviceName,
    int RefreshRate = 60)
{
    public int Width => Bounds.Right - Bounds.Left;
    public int Height => Bounds.Bottom - Bounds.Top;
}

public readonly record struct NativeRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

public readonly record struct SessionStatistics(
    double CaptureFps,
    double OutputFps,
    double GeneratedFps,
    double DroppedGeneratedFps,
    double AverageCaptureMilliseconds,
    int SourceWidth,
    int SourceHeight,
    int OutputWidth,
    int OutputHeight,
    double GpuUpscaleMilliseconds = 0,
    double GpuGeneratedFrameMilliseconds = 0,
    double GpuMotionMilliseconds = 0,
    double GpuPresentMilliseconds = 0)
{
    public int CapturedRate => (int)Math.Round(CaptureFps);
    public int SubmittedRate => (int)Math.Round(OutputFps);
    public double EffectiveMultiplier => CaptureFps > 0 ? OutputFps / CaptureFps : 0;
    public double GpuTotalMilliseconds { get; init; }
    internal string GpuTotalText => GpuTotalMilliseconds > 0
        ? $"{GpuTotalMilliseconds:0.00} ms"
        : "--";
}

public readonly record struct RenderFrameResult(
    int PresentedFrames,
    int GeneratedFrames,
    int DroppedGeneratedFrames,
    double NewestFrameSubmitMilliseconds);
