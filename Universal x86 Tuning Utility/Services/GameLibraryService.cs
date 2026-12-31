using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.Misc;

namespace Universal_x86_Tuning_Utility.Services;

public interface IGameLibraryService
{
    Task RefreshAsync(CancellationToken token = default, bool checkPackages = true);
    Task<IReadOnlyList<GameLibraryEntry>> LoadAsync(CancellationToken token = default);
    GameLibraryEntry AddExecutable(string path);
    Task LaunchAsync(GameLibraryEntry game);
}

public sealed class GameLibraryService : IGameLibraryService, IDisposable
{
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private int _scanVersion;
    private string? _iconsDirectory;

    public async Task RefreshAsync(CancellationToken token = default, bool checkPackages = true)
    {
        int version = Volatile.Read(ref _scanVersion);
        await _loadGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (version != _scanVersion) return;
            await Task.Run(() => Game_Manager.RefreshLibrary(checkPackages, token), token).ConfigureAwait(false);
            if (checkPackages) Interlocked.Increment(ref _scanVersion);
        }
        finally { _loadGate.Release(); }
    }

    public async Task<IReadOnlyList<GameLibraryEntry>> LoadAsync(CancellationToken token = default)
    {
        await RefreshAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var installed = Game_Manager.installedGames;
        var games = new List<GameLibraryEntry>(installed.Count);
        foreach (var game in installed)
        {
            token.ThrowIfCancellationRequested();
            string icon = string.IsNullOrEmpty(game.iconPath) ? game.imageLocation : game.iconPath;
            if (string.IsNullOrWhiteSpace(icon))
                icon = Path.Combine(Settings.Default.Path, "Assets", "GameImages", GetImages.CleanFileName(game.gameName) + ".jpeg");
            games.Add(new GameLibraryEntry
            {
                Id = game.gameID ?? "",
                Name = game.gameName,
                Launcher = game.appType,
                Path = game.path ?? "",
                Executable = game.exe ?? "",
                LaunchCommand = game.launchCommand,
                IconPath = icon
            });
        }
        RefreshStatistics(games);
        return games;
    }

    public GameLibraryEntry AddExecutable(string path)
    {
        _iconsDirectory ??= Directory.CreateDirectory(System.IO.Path.Combine(Settings.Default.Path, "Assets", "GameImages", "Manual")).FullName;
        var iconPath = System.IO.Path.Combine(_iconsDirectory, GetImages.CleanFileName(path) + ".ico");
        using (var icon = Icon.ExtractAssociatedIcon(path))
        {
            if (icon != null)
            {
                using var stream = File.Create(iconPath);
                icon.Save(stream);
            }
        }
        var entry = new GameLibraryEntry
        {
            Id = "0",
            LaunchCommand = path,
            Name = System.IO.Path.GetFileNameWithoutExtension(path),
            Launcher = "Manually added game",
            Path = System.IO.Path.GetDirectoryName(path) ?? "",
            Executable = path,
            IconPath = iconPath
        };
        Game_Manager.SaveManualGame(new Game_Manager.GameLauncherItem
        {
            gameID = entry.Id, gameName = entry.Name, appType = entry.Launcher,
            path = entry.Path, exe = entry.Executable, launchCommand = entry.LaunchCommand,
            iconPath = entry.IconPath
        });
        RefreshStatistics(new[] { entry });
        return entry;
    }

    private static void RefreshStatistics(IEnumerable<GameLibraryEntry> games)
    {
        try
        {
            var manager = new GameDataManager(Path.Combine(Settings.Default.Path, "gameData.json"));
            foreach (var game in games)
                ApplyStatistics(game, manager.GetPreset(game.Name));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            Serilog.Log.Warning(error, "Could not read game statistics");
        }
    }

    internal static void ApplyStatistics(GameLibraryEntry game, GameData? data)
    {
        game.FramesPerSecond = string.IsNullOrEmpty(data?.fpsData) || data.fpsData == "No Data" ? "–" : data.fpsData + " FPS";
        game.FrameTime = string.IsNullOrEmpty(data?.msData) || data.msData == "No Data" ? "–" : data.msData + " ms";
        game.PlayedSeconds = data?.PlayedSeconds ?? 0;
        game.Hardware = data?.Hardware ?? default;
    }

    public Task LaunchAsync(GameLibraryEntry game) => Task.Run(() =>
    {
        if (game.IsManual)
            Game_Manager.LaunchApp("0", "Exe", game.Executable, game.Executable);
        else
        {
            var command = game.LaunchCommand;
            var prefix = game.Launcher + "-";
            var suffix = "-" + game.Id + "-" + game.Name;
            if (command.StartsWith(prefix) && command.EndsWith(suffix))
                command = command.Substring(prefix.Length, command.Length - prefix.Length - suffix.Length);
            Game_Manager.LaunchApp(game.Id, game.Launcher, command, game.Path);
        }
    });

    public void Dispose() => _loadGate.Dispose();
}
