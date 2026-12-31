using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using RyzenSmu;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.AMD_Backend;
using Universal_x86_Tuning_Utility.Scripts.Intel_Backend;

namespace Universal_x86_Tuning_Utility.Services;

internal enum AutomationKind { Help, List, Status, Parameters, Show, Apply }

internal sealed record AutomationResult(int ExitCode, string Message, string[]? Items = null,
    string? Preset = null, string? Arguments = null, string[]? Warnings = null)
{
    internal static AutomationResult Fail(int exitCode, string message) => new(exitCode, message);
}

internal sealed record AutomationRequest(AutomationKind Kind, string? Preset = null, string[]? Parameters = null)
{
    internal const string HelpText =
        "Usage: \"" + Program.CliExecutableName + "\" [--json] --list-presets | --status | --list-parameters | --show-preset NAME\n" +
        "       \"" + Program.CliExecutableName + "\" [--json] --preset NAME\n" +
        "       \"" + Program.CliExecutableName + "\" [--json] --PARAMETER=VALUE [--PARAMETER=VALUE ...]\n" +
        "       \"" + Program.CliExecutableName + "\" --mcp\n" +
        "Tuning requires an elevated terminal. Use quotes around preset names containing spaces.";

    internal static AutomationRequest Parse(string[] args)
    {
        if (args.Length == 0 || args.Length > 256 || args.Any(arg => arg == null || arg.Length > 2048))
            throw new ArgumentException("Provide a valid command. Use --help for usage.");

        var first = args[0];
        if (args.Length == 1)
        {
            switch (first)
            {
                case "--help": case "-h": case "-?": return new(AutomationKind.Help);
                case "--list-presets": return new(AutomationKind.List);
                case "--status": return new(AutomationKind.Status);
                case "--list-parameters": return new(AutomationKind.Parameters);
            }
        }

        foreach (var (option, kind) in new[] { ("--preset", AutomationKind.Apply), ("--show-preset", AutomationKind.Show) })
        {
            string? name = args.Length == 2 && first == option ? args[1] :
                args.Length == 1 && first.StartsWith(option + "=", StringComparison.Ordinal) ? first[(option.Length + 1)..] : null;
            if (name != null)
            {
                if (name.Trim().Length == 0) throw new ArgumentException("Enter a preset name.");
                return new(kind, name);
            }
            if (first == option || first.StartsWith(option + "=", StringComparison.Ordinal))
                throw new ArgumentException("Enter one preset name. Preset selection and raw tuning cannot be combined.");
        }

        var flags = new List<string>();
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            if (!flag.Contains('='))
            {
                if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
                    flag += "=" + args[++index];
                else if (flag is "--enable-oc" or "--disable-oc" or "--max-performance" or "--power-saving")
                    flag += "=0";
            }
            if (!Regex.IsMatch(flag, @"\A--[a-zA-Z][a-zA-Z0-9-]*=[^\s=]+\z", RegexOptions.CultureInvariant))
                throw new ArgumentException("Use --parameter=value or --parameter value. See --help.");
            flags.Add(flag);
        }
        return new(AutomationKind.Apply, Parameters: flags.ToArray());
    }
}

internal static class AutomationCommands
{
    private static readonly object ReadLock = new();
    private static readonly string[] PremadeNames = { "Eco Preset", "Balanced Preset", "Performance Preset", "Extreme Preset" };

    internal static AutomationResult Read(AutomationRequest request)
    {
        lock (ReadLock)
        {
            if (request.Kind == AutomationKind.Status)
            {
                Settings.Default.Reload();
                var settings = Settings.Default;
                var arguments = settings.CommandString?.Trim() ?? "";
                var preset = MetadataMatches(arguments) ? NameForDisplay(settings.LastAutomationPreset) : null;
                return new(0, arguments.Length == 0 ? "No last-used settings are saved." :
                    (preset == null ? "" : $"Preset: {preset}{Environment.NewLine}") + $"Last-used arguments: {arguments}",
                    Preset: preset, Arguments: arguments);
            }

            Family.setCpuFamily(configureSmu: request.Kind is AutomationKind.Parameters or AutomationKind.Show);
            var catalog = new PresetCatalogService(AppContext.BaseDirectory);
            if (request.Kind == AutomationKind.List)
                return new(0, "", catalog.GetAutomationNames().OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray());
            if (request.Kind == AutomationKind.Parameters)
            {
                var options = SMUCommands.commands.Select(command => command.Item1)
                    .Where(name => IsRawSmuParameter(name) && RyzenManualTuning.SupportsParameter(Family.FAM, name))
                    .Concat(new[] { "Win-Power", "Win-CPU" });
                if (Family.TYPE == Family.ProcessorType.Intel)
                    options = options.Concat(IntelTuningCommands.Core.Concat(IntelTuningCommands.Advanced)
                        .Where(name => IntelTuningCommands.IsAvailable(name, Family.CPUModel)));
                else if (options.Contains("tctl-temp", StringComparer.Ordinal)) options = options.Append("tctl-limit");
                return new(0, "", options.Distinct(StringComparer.Ordinal).OrderBy(name => name, StringComparer.Ordinal)
                    .Select(name => "--" + name).ToArray());
            }

            var (key, commands) = ResolvePreset(catalog, request.Preset!);
            return new(0, commands, Preset: NameForDisplay(key), Arguments: commands);
        }
    }

    internal static async Task<AutomationResult> ExecuteAsync(string[] args, Action<string>? prepare = null)
    {
        try
        {
            var request = AutomationRequest.Parse(args);
            if (request.Kind != AutomationKind.Apply)
                return AutomationResult.Fail(2, "This connection only accepts tuning commands.");

            string? key = null;
            var commands = request.Parameters ?? Array.Empty<string>();
            if (request.Preset != null)
            {
                var preset = ResolvePreset(new PresetCatalogService(AppContext.BaseDirectory), request.Preset);
                key = preset.Name;
                commands = preset.Commands.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            }

            var applied = await RyzenAdj_To_UXTU.ApplyFromAutomationAsync(commands, key != null, prepare, (accepted, complete) =>
            {
                var selectedKey = complete ? key : null;
                var settings = Settings.Default;
                settings.CommandString = accepted;
                settings.LastAutomationArguments = accepted;
                settings.LastAutomationPreset = selectedKey ?? "";
                settings.premadePreset = PremadeIndex(selectedKey);
                settings.cstmPreset = settings.premadePreset == -1 ? selectedKey ?? "" : "";
                settings.Save();
                LastAppliedSettingsService.Update(accepted, NameForDisplay(selectedKey),
                    settings.premadePreset >= 0, fromAutomation: true, isGlobal: true);
            }).ConfigureAwait(false);

            return new(applied.Warnings.Length == 0 ? 0 : 4,
                applied.Arguments.Length == 0 ? "No tuning parameters were applied." :
                applied.Warnings.Length > 0 ? "Some tuning parameters were not applied." :
                key == null ? "Tuning parameters applied." : $"Applied preset: {NameForDisplay(key)}",
                Preset: applied.Complete ? NameForDisplay(key) : null, Arguments: applied.Arguments, Warnings: applied.Warnings);
        }
        catch (ArgumentException ex) { return AutomationResult.Fail(2, ex.Message); }
        catch (Exception ex) { return AutomationResult.Fail(1, ex.Message); }
    }

    internal static void RestoreLastApplied()
    {
        var arguments = Settings.Default.CommandString?.Trim() ?? "";
        if (MetadataMatches(arguments))
        {
            var key = Settings.Default.LastAutomationPreset;
            LastAppliedSettingsService.Update(arguments, NameForDisplay(key), PremadeIndex(key) >= 0, fromAutomation: true, restored: true);
        }
    }

    private static bool MetadataMatches(string arguments) =>
        arguments.Length != 0 && string.Equals(arguments, Settings.Default.LastAutomationArguments, StringComparison.Ordinal);

    private static (string Name, string Commands) ResolvePreset(PresetCatalogService catalog, string name)
    {
        var names = catalog.GetAutomationNames();
        var key = names.FirstOrDefault(item => item == name);
        if (key == null)
        {
            var matches = names.Where(item => string.Equals(item.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1) throw new ArgumentException("More than one preset matches. Use the exact name from --list-presets.");
            key = matches.SingleOrDefault() ?? throw new ArgumentException($"Preset not found: {name.Trim()}");
        }
        var commands = catalog.GetAutomationCommands(key);
        if (string.IsNullOrWhiteSpace(commands)) throw new ArgumentException($"The preset has no tuning commands: {key}");
        return (key, commands.Trim());
    }

    private static int PremadeIndex(string? key) => key?.StartsWith("PM - ", StringComparison.Ordinal) == true
        ? Array.IndexOf(PremadeNames, key[5..]) : -1;

    private static string? NameForDisplay(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : PremadeIndex(key) >= 0 ? key[5..] : key;

    internal static bool IsAsusProduct(string product) =>
        new[] { "ROG", "TUF", "Ally", "Flow", "Vivobook", "Zenbook" }.Any(name =>
            product.Contains(name, StringComparison.OrdinalIgnoreCase));

    private static bool IsRawSmuParameter(string name) =>
        !name.StartsWith("get-", StringComparison.Ordinal) && name is not ("enable-feature" or "disable-feature");

    internal static bool IsSupportedRaw(string name, string value)
    {
        if (name == "Win-Power") return value is "0" or "1" or "2";
        if (name == "Win-CPU")
        {
            var values = value.Split(',');
            return values.Length is 4 or 6 or 7 && values.All(item => int.TryParse(item, NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out _));
        }
        if (Family.TYPE == Family.ProcessorType.Intel)
            return IntelTuningCommands.IsAvailable(name, Family.CPUModel) && IntelTuningCommands.IsValid(name, value);
        return IsRawSmuParameter(name) && SMUCommands.Supports(name == "tctl-limit" ? "tctl-temp" : name) &&
            uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            (!Family.IsSmu8 || Smu8Commands.IsValid(name, number)) &&
            (name is not ("apu-skin-temp" or "dgpu-skin-temp") || number <= uint.MaxValue / 256) &&
            (!RyzenManualTuning.IsManualCommand(name) || RyzenManualTuning.IsValidCommand(Family.FAM, name, number));
    }
}
