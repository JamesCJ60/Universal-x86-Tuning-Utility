using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.AMD_Backend;

namespace Universal_x86_Tuning_Utility.Services;

public interface IPresetCatalogService
{
    IReadOnlyList<string> GetNames();
    string GetCommands(string name);
}

public sealed class PresetCatalogService : IPresetCatalogService
{
    private static readonly string[] PremadeNames =
        { "PM - Eco Preset", "PM - Balanced Preset", "PM - Performance Preset", "PM - Extreme Preset" };
    private readonly string? _directory;

    public PresetCatalogService() { }
    internal PresetCatalogService(string directory) => _directory = directory;

    internal const string LegacyPresetFile = "amdLegacyPresets.json";

    internal static string CustomPresetFileName => Family.IsPreZen ? LegacyPresetFile : Family.TYPE switch
    {
        Family.ProcessorType.Amd_Apu => "apuPresets.json",
        Family.ProcessorType.Amd_Desktop_Cpu => "amdDtCpuPresets.json",
        Family.ProcessorType.Intel => "intelPresets.json",
        _ => LegacyPresetFile
    };

    private PresetManager CreateManager() => new(Path.Combine(_directory ?? Settings.Default.Path, CustomPresetFileName));

    public IReadOnlyList<string> GetNames()
    {
        var names = new List<string> { "None" };
        names.AddRange(PremadeNames);
        names.AddRange(CreateManager().GetPresetNames());
        return names.Distinct().ToList();
    }

    internal IReadOnlyList<string> GetAutomationNames() =>
        PremadeNames.Concat(CreateManager().GetPresetNames()).Distinct(StringComparer.Ordinal).ToArray();

    internal static int PremadeIndex(string? name) => Array.IndexOf(PremadeNames, name);

    internal string GetAutomationCommands(string name) => PremadeIndex(name) >= 0
        ? GetPremadeCommands(name, includeImages: false) : GetCustomCommands(CreateManager().GetPreset(name));

    public string GetCommands(string name)
    {
        if (string.IsNullOrEmpty(name) || name == "None") return string.Empty;
        if (PremadeIndex(name) < 0) return GetCustomCommands(CreateManager().GetPreset(name));
        return GetPremadeCommands(name, includeImages: true);
    }

    internal static string GetCustomCommands(Preset? preset)
    {
        string commands = PresetCommandBuilder.NormalisePresetCommands(preset?.commandValue ?? string.Empty);
        if (!Family.IsZen || preset?.IsAmdOC != true)
            return commands;

        string manualCommands = RyzenManualTuning.BuildCommands(Family.FAM, preset.amdClock, preset.amdVID);
        var otherCommands = commands.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => !RyzenManualTuning.IsManualCommand(token.Split('=', 2)[0].TrimStart('-')));
        return (string.Join(' ', otherCommands) + " " + manualCommands).Trim();
    }

    private static string GetPremadeCommands(string name, bool includeImages)
    {
        PremadePresets.SetPremadePresets(includeImages);
        return name switch
        {
            "PM - Eco Preset" => PremadePresets.EcoPreset,
            "PM - Balanced Preset" => PremadePresets.BalPreset,
            "PM - Performance Preset" => PremadePresets.PerformancePreset,
            "PM - Extreme Preset" => PremadePresets.ExtremePreset,
            _ => string.Empty
        };
    }
}
