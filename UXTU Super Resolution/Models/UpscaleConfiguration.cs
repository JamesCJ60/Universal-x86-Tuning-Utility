using Vortice;

namespace Universal_x86_Tuning_Utility.SuperResolution.Models;

public enum UpscalingModel
{
    Quality,
    Performance,
    CaptureOnly
}

public enum ComputePrecision
{
    Auto,
    Fp16,
    Fp32
}

public sealed record GraphicsAdapterOption(Luid? AdapterLuid, string DisplayName)
{
    public static GraphicsAdapterOption Automatic { get; } = new(null, "Automatic");
}

public sealed record UpscaleConfiguration(
    ScalingPreset Scaling,
    int? CustomSourceWidth,
    int? CustomSourceHeight,
    UpscalingModel Model,
    ComputePrecision Precision,
    GraphicsAdapterOption GraphicsAdapter,
    double Sharpness,
    bool IsFrameGenerationEnabled,
    int GeneratedFrameCount,
    bool StretchToFill,
    bool VBlankSync,
    bool WriteDiagnosticsLog = false,
    bool LiteFrameGeneration = false)
{
    public const int MaxGeneratedFrames = 7;
    public bool FixedFrameGeneration { get; init; }
    public bool IncludeInScreenshots { get; init; }
}
