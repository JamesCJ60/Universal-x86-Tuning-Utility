namespace Universal_x86_Tuning_Utility.SuperResolution.Models;

public sealed record ScalingPreset(double? ScaleFactor, bool IsCustom = false)
{
    public static IReadOnlyList<ScalingPreset> All { get; } =
    [
        new(ScaleFactor: null),
        new(0.77),
        new(0.67),
        new(0.59),
        new(0.50),
        new(0.33),
        new(null, true)
    ];
}
