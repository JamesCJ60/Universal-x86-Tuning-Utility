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

/// <summary>Uses the existing Windows preset files without changing their JSON format.</summary>
public sealed class PresetCatalogService : IPresetCatalogService
{
    private static readonly string[] PremadeNames =
        { "PM - Eco Preset", "PM - Balanced Preset", "PM - Performance Preset", "PM - Extreme Preset" };
    private readonly string? _directory;

    public PresetCatalogService() { }
    internal PresetCatalogService(string directory) => _directory = directory;

    private PresetManager CreateManager() => new(Path.Combine(_directory ?? Settings.Default.Path, Family.TYPE switch
    {
        Family.ProcessorType.Amd_Apu => "apuPresets.json",
        Family.ProcessorType.Amd_Desktop_Cpu => "amdDtCpuPresets.json",
        _ => "intelPresets.json"
    }));

    public IReadOnlyList<string> GetNames()
    {
        var names = new List<string> { "None" };
        names.AddRange(PremadeNames);
        names.AddRange(CreateManager().GetPresetNames());
        return names.Distinct().ToList();
    }

    internal IReadOnlyList<string> GetAutomationNames() =>
        PremadeNames.Concat(CreateManager().GetPresetNames()).Distinct(StringComparer.Ordinal).ToArray();

    internal string GetAutomationCommands(string name) => Array.IndexOf(PremadeNames, name) >= 0
        ? GetPremadeCommands(name, includeImages: false) : GetCustomCommands(CreateManager().GetPreset(name));

    public string GetCommands(string name)
    {
        if (string.IsNullOrEmpty(name) || name == "None") return string.Empty;
        if (!name.StartsWith("PM -")) return GetCustomCommands(CreateManager().GetPreset(name));
        return GetPremadeCommands(name, includeImages: true);
    }

    internal static string GetCustomCommands(Preset? preset)
    {
        string commands = preset?.commandValue ?? string.Empty;
        if (preset?.IsAmdOC != true || Family.TYPE is not (Family.ProcessorType.Amd_Apu or Family.ProcessorType.Amd_Desktop_Cpu))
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
