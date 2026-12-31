using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using static Universal_x86_Tuning_Utility.Scripts.Game_Manager;

namespace Universal_x86_Tuning_Utility.Services;

internal static class GamePresetService
{
    private const string Global = "Global";
    private static readonly object Sync = new();
    private static readonly PresetCatalogService Catalogue = new();
    private static Dictionary<string, string>? assignments;
    private static GameLauncherItem? lastGame;
    private static bool changed;
    private static Task pending = Task.CompletedTask;
    private static volatile LastAppliedSettings? active;
    internal static volatile bool Suspended;
    private static bool CanApply => !Suspended && Settings.Default.isTrack && !Settings.Default.isAdaptiveModeRunning;
    internal static LastAppliedSettings? Active => active;
    internal static string ReapplyCommands => active?.Arguments ?? LastAppliedSettingsService.Global?.Arguments
        ?? Settings.Default.CommandString?.Trim() ?? "";
    private static string FileName => Path.Combine(Settings.Default.Path, "gamePresets.json");

    internal static IReadOnlyList<string> GetNames()
    {
        try
        {
            return Catalogue.GetAutomationNames().Where(name => !string.IsNullOrWhiteSpace(name) && name != Global)
                .Prepend(Global).ToArray();
        }
        catch (Exception error)
        {
            Serilog.Log.Warning(error, "Could not load game preset options");
            return new[] { Global };
        }
    }

    internal static string GetCommands(string name)
    {
        if (name == Global) return LastAppliedSettingsService.Global?.Arguments ?? "";
        try { return Catalogue.GetAutomationCommands(name).Trim(); }
        catch (Exception error)
        {
            Serilog.Log.Warning(error, "Could not resolve game preset {Preset}", name);
            return "";
        }
    }

    private static string Key(string launcher, string id, string exe, string name)
    {
        if (launcher == "Manually added game") return launcher + ":" + exe;
        if (launcher == "Microsoft Store" && id?.Split('_') is { Length: 5 } package)
            return launcher + ":" + package[0] + "_" + package[4];
        return launcher + ":" + (string.IsNullOrWhiteSpace(id) || id == "0" ? name : id);
    }

    private static string Key(GameLibraryEntry game) => Key(game.Launcher, game.Id, game.Executable, game.Name);

    private static Dictionary<string, string> Assignments => assignments ??= LoadAssignments();

    private static Dictionary<string, string> LoadAssignments()
    {
        var presets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(FileName)) return presets;
        var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FileName));
        if (saved == null) return presets;
        foreach (var (key, name) in saved)
        {
            if (!presets.TryAdd(key, name) && presets[key] != name)
                presets[key] = Global;
        }
        return presets;
    }

    private static string Lookup(string key)
    {
        try
        {
            return Assignments.TryGetValue(key, out var name) && !string.IsNullOrWhiteSpace(name) ? name : Global;
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            Serilog.Log.Warning(error, "Could not load game presets");
            return Global;
        }
    }

    internal static string GetPreset(GameLibraryEntry game)
    {
        lock (Sync) return Lookup(Key(game));
    }

    internal static bool SetPreset(GameLibraryEntry game, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        lock (Sync)
        {
            try
            {
                var key = Key(game);
                if (Assignments.GetValueOrDefault(key, Global) == name) return true;
                if (name != Global && GetCommands(name).Length == 0) return false;
                var updated = new Dictionary<string, string>(Assignments, StringComparer.OrdinalIgnoreCase);
                if (name == Global) updated.Remove(key);
                else updated[key] = name;
                var path = FileName;
                File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(updated));
                File.Move(path + ".tmp", path, true);
                assignments = updated;
                if (lastGame is { } running && key.Equals(Key(running.appType, running.gameID, running.exe, running.gameName),
                        StringComparison.OrdinalIgnoreCase))
                    changed = true;
                return true;
            }
            catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
            {
                Serilog.Log.Warning(error, "Could not save game preset");
                return false;
            }
        }
    }

    internal static Task UpdateAsync(GameLauncherItem? game)
    {
        lock (Sync)
        {
            if (game != null && !CanApply) game = null;
            if (ReferenceEquals(game, lastGame) && !changed) return pending;
            lastGame = game;
            changed = false;
            var name = game == null ? Global : Lookup(Key(game.appType, game.gameID, game.exe, game.gameName));
            string commands = name == Global ? "" : GetCommands(name);
            LastAppliedSettings? target = null;
            if (commands.Length != 0)
            {
                var premade = PresetCatalogService.PremadeIndex(name) >= 0;
                target = new(commands, premade ? name[5..] : name, premade);
            }
            if (pending.IsCompleted && target == active) return Task.CompletedTask;
            return pending = RyzenAdj_To_UXTU.SwitchGamePresetAsync(target);
        }
    }

    internal static LastAppliedSettings? Switch(LastAppliedSettings? target)
    {
        if (target != null && !CanApply) target = null;
        if (target == active) return null;
        if (target == null)
        {
            Release();
            var global = LastAppliedSettingsService.Global;
            if (global?.LocalizePresetName != true) LastAppliedSettingsService.ClearPremade();
            if (global == null && Settings.Default.isAdaptiveModeRunning) AppliedPowerLimits.Publish(AppliedPowerLimits.Empty);
            return global;
        }
        active = target;
        var sr = target.Arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault(token => token.StartsWith("--UXTUSR=", StringComparison.Ordinal));
        SuperResolutionService.SetGameProfile(sr?["--UXTUSR=".Length..]);
        if (sr != null && !target.LocalizePresetName) LastAppliedSettingsService.ClearPremade();
        return target;
    }

    internal static void Release()
    {
        if (active == null) return;
        active = null;
        SuperResolutionService.SetGameProfile(null);
    }
}
