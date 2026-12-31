using System;
using System.Globalization;
using Universal_x86_Tuning_Utility.SuperResolution.Graphics;
using Universal_x86_Tuning_Utility.SuperResolution.Models;

namespace Universal_x86_Tuning_Utility.Services;

public interface ISuperResolutionState
{
    SuperResolutionOptions SuperResolution { get; }
    bool IsUXTUSREnabled { get; }
    bool IsVSyncEnabled { get; }
    bool IsAutoCapEnabled { get; }
    double Sharp { get; }
    int ResScaleIndex { get; }
}

public sealed record SuperResolutionOptions
{
    public int ModelIndex { get; set; }
    public int PrecisionIndex { get; set; }
    public int AdapterIndex { get; set; }
    public int SourceWidth { get; set; } = 1280;
    public int SourceHeight { get; set; } = 720;
    public int GeneratedFrameCount { get; set; }
    public bool LiteFrameGeneration { get; set; }
    public bool FixedFrameGeneration { get; set; }
    public bool StretchToFill { get; set; }
    public bool IncludeInScreenshots { get; set; }

    public string BuildCommand(ISuperResolutionState state) =>
        FormattableString.Invariant($"--UXTUSR={state.IsUXTUSREnabled}-{state.IsVSyncEnabled}-{state.Sharp / 100:0.####}-{state.ResScaleIndex}-{state.IsAutoCapEnabled}-{ModelIndex}-{PrecisionIndex}-{AdapterIndex}-{SourceWidth}-{SourceHeight}-{GeneratedFrameCount}-{LiteFrameGeneration}-{StretchToFill}-{IncludeInScreenshots}-{FixedFrameGeneration} ");

    internal static SuperResolutionProfile Parse(string value)
    {
        var fields = value.Split('-');
        if (fields.Length is not (5 or 14 or 15))
            throw new FormatException("Invalid SR settings.");

        int Number(int index, int minimum, int maximum)
        {
            if (!int.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
                number < minimum || number > maximum)
                throw new FormatException("Invalid SR parameter.");
            return number;
        }

        var sharpness = double.Parse(fields[2].Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        if (!double.IsFinite(sharpness) || sharpness < 0 || sharpness > 1)
            throw new FormatException("Invalid SR sharpness.");

        var options = fields.Length == 5 ? new SuperResolutionOptions() : new SuperResolutionOptions
        {
            ModelIndex = Number(5, 0, 2),
            PrecisionIndex = Number(6, 0, 2),
            AdapterIndex = Number(7, 0, int.MaxValue),
            SourceWidth = Number(8, 320, 16384),
            SourceHeight = Number(9, 180, 16384),
            GeneratedFrameCount = Number(10, 0, UpscaleConfiguration.MaxGeneratedFrames),
            LiteFrameGeneration = bool.Parse(fields[11]),
            StretchToFill = bool.Parse(fields[12]),
            IncludeInScreenshots = bool.Parse(fields[13]),
            FixedFrameGeneration = fields.Length == 15 && bool.Parse(fields[14])
        };
        return new(bool.Parse(fields[0]), bool.Parse(fields[1]), sharpness, Number(3, 0, ScalingPreset.All.Count - 1), bool.Parse(fields[4]), options);
    }
}

internal sealed record SuperResolutionProfile(bool Enabled, bool Sync, double Sharpness, int Scale, bool Recapture, SuperResolutionOptions Options)
{
    public UpscaleConfiguration CreateConfiguration()
    {
        var adapter = GraphicsAdapterOption.Automatic;
        if (Options.AdapterIndex > 0)
        {
            var adapters = GraphicsAdapterCatalog.GetAvailableAdapters();
            if (Options.AdapterIndex < adapters.Count)
                adapter = adapters[Options.AdapterIndex];
        }

        var preset = ScalingPreset.All[Scale];
        var model = (UpscalingModel)Options.ModelIndex;
        var frames = model == UpscalingModel.CaptureOnly ? 0 : Options.GeneratedFrameCount;
        return new UpscaleConfiguration(preset, preset.IsCustom ? Options.SourceWidth : null, preset.IsCustom ? Options.SourceHeight : null,
            model, (ComputePrecision)Options.PrecisionIndex, adapter,
            Sharpness, frames > 0, frames, Options.StretchToFill, Sync && frames == 0, LiteFrameGeneration: frames > 0 && Options.LiteFrameGeneration)
        {
            IncludeInScreenshots = Options.IncludeInScreenshots,
            FixedFrameGeneration = frames > 0 && Options.FixedFrameGeneration
        };
    }
}
