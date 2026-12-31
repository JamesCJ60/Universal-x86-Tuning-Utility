using GameLib.Core;
using Microsoft.Win32;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Xml;
using System.Xml.Linq;
using Universal_x86_Tuning_Utility.Scripts.Intel_Backend;
using Windows.Management.Deployment;

namespace Universal_x86_Tuning_Utility.Scripts
{
    internal class Game_Manager
    {
        public class GameLauncherItem
        {
            public string gameID { get; set; } = "";
            public string gameName { get; set; } = "";
            public string appType { get; set; } = "";
            public string launchCommand { get; set; } = "";
            public string path { get; set; } = "";
            public string exe { get; set; } = "";
            public string imageLocation { get; set; } = "";
            public string iconPath { get; set; } = "";
        }

        private static volatile List<GameLauncherItem> _installedGames = new();
        internal static event Action? LibraryChanged;
        internal static IReadOnlyList<GameLauncherItem> installedGames => _installedGames;

        internal static IReadOnlyList<GameLauncherItem> RefreshLibrary(bool checkPackages = false, CancellationToken token = default)
        {
            var previous = _installedGames;
            if (!checkPackages && previous.Count != 0) return previous;
            var games = syncGame_Library(checkPackages: checkPackages, token: token);
            lock (ManualGamesLock)
            {
                token.ThrowIfCancellationRequested();
                if (previous != _installedGames)
                {
                    if (!checkPackages) return _installedGames;
                    games.RemoveAll(game => game.appType == "Manually added game");
                    games.AddRange(LoadManualGames());
                    games.Sort((left, right) => string.Compare(left.gameName, right.gameName, StringComparison.CurrentCultureIgnoreCase));
                }
                _installedGames = games;
            }
            LibraryChanged?.Invoke();
            return games;
        }

        private static readonly GameLauncherItem[] Emulators =
        {
            new() { gameName = "Yuzu", path = "yuzu.exe" },
            new() { gameName = "RPCS3", path = "rpcs3.exe" },
            new() { gameName = "Cemu", path = "cemu.exe" },
            new() { gameName = "Dolphin", path = "Dolphin.exe" },
            new() { gameName = "Citra", path = "citra.exe" }
        };
        internal static IEnumerable<GameLauncherItem> AdaptiveGames => installedGames.Concat(Emulators);

        private static readonly object ManualGamesLock = new();

        public static void SaveManualGame(GameLauncherItem game)
        {
            if (game == null || string.IsNullOrWhiteSpace(game.exe))
                return;

            try
            {
                lock (ManualGamesLock)
                {
                    List<GameLauncherItem> games = LoadManualGames();
                    games.RemoveAll(existing => string.Equals(existing.exe, game.exe, StringComparison.OrdinalIgnoreCase));
                    games.Add(game);

                    string path = GetManualGamesPath();
                    string temporaryPath = path + ".tmp";
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(temporaryPath, JsonConvert.SerializeObject(games, Newtonsoft.Json.Formatting.Indented));
                    File.Move(temporaryPath, path, true);
                    var updatedGames = _installedGames.ToList();
                    updatedGames.RemoveAll(existing => existing.appType == game.appType && string.Equals(existing.exe, game.exe, StringComparison.OrdinalIgnoreCase));
                    updatedGames.Add(game);
                    _installedGames = updatedGames;
                }
            }
            catch (Exception ex)
            {
                Misc.DiagnosticLogger.LogError(ex, "Failed to save manually added game");
                throw;
            }

            LibraryChanged?.Invoke();
        }

        private static List<GameLauncherItem> LoadManualGames()
        {
            try
            {
                string path = GetManualGamesPath();
                if (!File.Exists(path))
                    return new List<GameLauncherItem>();

                return JsonConvert.DeserializeObject<List<GameLauncherItem>>(File.ReadAllText(path))
                    ?.Where(game => !string.IsNullOrWhiteSpace(game.exe) && File.Exists(game.exe))
                    .ToList() ?? new List<GameLauncherItem>();
            }
            catch (Exception ex)
            {
                Misc.DiagnosticLogger.LogError(ex, "Failed to load manually added games");
                return new List<GameLauncherItem>();
            }
        }

        private static string GetManualGamesPath() => Path.Combine(Universal_x86_Tuning_Utility.Properties.Settings.Default.Path, "manualGames.json");

        private static readonly Func<LauncherOptions, ILauncher>[] LauncherFactories =
        {
            options => new GameLib.Plugin.BattleNet.BattleNetLauncher(options),
            options => new GameLib.Plugin.Epic.EpicLauncher(options),
            options => new GameLib.Plugin.Gog.GogLauncher(options),
            options => new GameLib.Plugin.Origin.OriginLauncher(options),
            options => new GameLib.Plugin.RiotGames.RiotGamesLauncher(options),
            options => new GameLib.Plugin.Rockstar.RockstarLauncher(options),
            options => new GameLib.Plugin.Steam.SteamLauncher(options),
            options => new GameLib.Plugin.Ubisoft.UbisoftLauncher(options)
        };

        private static List<GameLauncherItem> LoadLauncherGames(Func<LauncherOptions, ILauncher> createLauncher, CancellationToken token)
        {
            var games = new List<GameLauncherItem>();
            ILauncher? launcher = null;
            try
            {
                launcher = createLauncher(new LauncherOptions { QueryOnlineData = false });
                launcher.Refresh(token);
                foreach (var game in launcher.Games)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (string.IsNullOrWhiteSpace(game.Name) || (launcher.Name == "Steam" && game.Id == "228980"))
                            continue;

                        var directory = game.InstallDir ?? string.Empty;
                        var id = game.Id;
                        var launcherName = launcher.Name;
                        var command = game.LaunchString ?? string.Empty;
                        if (launcherName is "Origin" or "Rockstar Games" or "Ubisoft Connect" or "Battle.net")
                        {
                            if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory)) continue;
                            directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                            if (launcherName == "Origin" && EaContentIds(directory) is string contentIds)
                            {
                                id = contentIds;
                                launcherName = "EA app";
                            }
                            if (game is GameLib.Plugin.BattleNet.Model.BattleNetGame battle)
                                id = BattleCode(battle.ProductCode, game.Id);
                            if (launcherName is "Rockstar Games" or "Battle.net")
                                command = launcher.Executable ?? "";
                        }
                        var executable = launcher.Name switch
                        {
                            "Steam" => FindSteamExecutable(game),
                            "Battle.net" when id == "ZEUS" => "BlackOpsColdWar",
                            "Battle.net" or "Origin" or "Rockstar Games" or "Ubisoft Connect" when !string.IsNullOrWhiteSpace(game.Executable) =>
                                Path.GetFileNameWithoutExtension(game.Executable),
                            _ => Path.GetFileNameWithoutExtension(directory)
                        };

                        games.Add(new GameLauncherItem
                        {
                            gameName = game.Name,
                            gameID = id,
                            launchCommand = command,
                            path = directory,
                            exe = executable,
                            appType = launcherName
                        });
                    }
                    catch (Exception error)
                    {
                        Misc.DiagnosticLogger.LogError(error, $"Failed to read a game from {launcher.GetType().Name}");
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Misc.DiagnosticLogger.LogError(error, $"Failed to load games from {launcher?.GetType().Name ?? "a launcher plugin"}");
            }
            return games;
        }

        private static string BattleCode(string? product, string id)
        {
            var code = string.IsNullOrWhiteSpace(product) ? id : product;
            return code.ToLowerInvariant() switch
            {
                "fenris" => "Fen",
                "wow_classic" => "WoWC",
                "prometheus" => "Pro",
                "diablo3" => "D3",
                "hs_beta" => "WTCG",
                "heroes" => "Hero",
                "viper" => "VIPR",
                "lazarus" => "LAZR",
                _ => code
            };
        }

        private static bool IsProductId(string value) => value.Length is > 0 and <= 128 &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');

        private static string? EaContentIds(string directory)
        {
            var file = Path.Combine(directory, "__Installer", "installerdata.xml");
            if (!File.Exists(file)) return null;
            try
            {
                using var xml = XmlReader.Create(file, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = 4_000_000
                });
                var ids = XDocument.Load(xml).Descendants()
                    .Where(x => x.Name.LocalName.Equals("contentID", StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Value.Trim()).Where(IsProductId).Distinct(StringComparer.OrdinalIgnoreCase).Take(128);
                var result = string.Join(",", ids);
                return result.Length == 0 ? null : result;
            }
            catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        private static void AddClientGames(List<GameLauncherItem> games, CancellationToken token)
        {
            var paths = new HashSet<string>(games.Where(game => !string.IsNullOrWhiteSpace(game.path))
                .Select(game => Path.TrimEndingDirectorySeparator(game.path)), StringComparer.OrdinalIgnoreCase);
            foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
            {
                using var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                foreach (var branch in new[] { @"SOFTWARE\Origin Games", @"SOFTWARE\EA Games", @"SOFTWARE\Ubisoft\Launcher\Installs" })
                {
                    try
                    {
                        using var root = hive.OpenSubKey(branch);
                        if (root == null) continue;
                        var ubisoft = branch.EndsWith(@"\Installs", StringComparison.Ordinal);
                        foreach (var key in root.GetSubKeyNames())
                        {
                            token.ThrowIfCancellationRequested();
                            if (ubisoft && !uint.TryParse(key, out _)) continue;
                            using var record = root.OpenSubKey(key);
                            var path = (record?.GetValue("InstallDir") as string ?? record?.GetValue("Install Dir") as string)?.Trim('"');
                            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !Directory.Exists(path)) continue;
                            path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                            if (paths.Contains(path)) continue;
                            var id = ubisoft ? key : EaContentIds(path);
                            if (id == null && branch == @"SOFTWARE\Origin Games" && IsProductId(key)) id = key;
                            if (id == null) continue;
                            var displayName = record?.GetValue("DisplayName") as string;
                            paths.Add(path);
                            games.Add(new GameLauncherItem
                            {
                                gameID = id,
                                gameName = string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(path) : displayName,
                                path = path,
                                appType = ubisoft ? "Ubisoft Connect" : "EA app"
                            });
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
                    {
                        Misc.DiagnosticLogger.LogError(ex, "Failed to read installed games from " + branch);
                    }
                }
            }
        }

        private static string FindSteamExecutable(IGame game)
        {
            var executables = game.Executables?.Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.GetFileNameWithoutExtension(path) ?? string.Empty).ToArray();
            if (executables == null || executables.Length == 0)
                return string.Empty;
            if (executables.Length == 1)
                return executables[0];

            var words = game.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            bool callOfDuty = game.Name.Contains("Call of duty", StringComparison.OrdinalIgnoreCase);
            return executables.FirstOrDefault(executable =>
                (callOfDuty && executable.Contains("cod", StringComparison.OrdinalIgnoreCase)) ||
                words.Any(word => executable.Contains(word, StringComparison.OrdinalIgnoreCase))) ?? string.Empty;
        }

        private static void AddStoreGames(List<GameLauncherItem> games, bool checkPackages, CancellationToken token)
        {
            try
            {
                var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var drive in DriveInfo.GetDrives())
                {
                    token.ThrowIfCancellationRequested();
                    if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable)
                        continue;
                    try
                    {
                        var root = Path.Combine(drive.Name, "XboxGames");
                        if (Directory.Exists(root))
                            foreach (var directory in Directory.EnumerateDirectories(root))
                                directories.Add(Path.GetFileName(directory));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        Misc.DiagnosticLogger.LogError(error, "Failed to read an Xbox games directory");
                    }
                }

                if (directories.Count == 0 && !checkPackages)
                    return;

                foreach (var package in new PackageManager().FindPackagesForUser(string.Empty))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (package.IsFramework || package.IsResourcePackage || package.IsBundle ||
                            package.SignatureKind != Windows.ApplicationModel.PackageSignatureKind.Store ||
                            package.Id.Name is "Microsoft.GamingApp" or "Microsoft.GamingServices" or "Microsoft.XboxApp" or
                                "Microsoft.XboxGamingOverlay" or "Microsoft.XboxGameOverlay" or "Microsoft.XboxIdentityProvider" or
                                "Microsoft.XboxSpeechToTextOverlay" or "Microsoft.Xbox.TCUI" ||
                            string.IsNullOrWhiteSpace(package.DisplayName))
                            continue;

                        var location = package.EffectivePath;
                        if (!directories.Contains(package.DisplayName) && !(checkPackages && IsXboxGame(location)))
                            continue;

                        games.Add(new GameLauncherItem
                        {
                            gameName = package.DisplayName,
                            gameID = package.Id.FullName,
                            launchCommand = package.Id.FullName,
                            path = location,
                            appType = "Microsoft Store",
                            imageLocation = package.Logo?.LocalPath ?? string.Empty
                        });
                    }
                    catch (Exception error)
                    {
                        Misc.DiagnosticLogger.LogError(error, "Failed to read a Microsoft Store game");
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception error)
            {
                Misc.DiagnosticLogger.LogError(error, "Failed to load Microsoft Store games");
            }
        }

        private static bool IsXboxGame(string path) =>
            !string.IsNullOrEmpty(path) &&
            (File.Exists(Path.Combine(path, "MicrosoftGame.config")) ||
             File.Exists(Path.Combine(path, "Content", "MicrosoftGame.config")) ||
             File.Exists(Path.Combine(path, "xboxservices.config")));

        public static List<GameLauncherItem> syncGame_Library(bool isAdaptive = false, bool checkPackages = false, CancellationToken token = default)
        {
            var games = LauncherFactories.AsParallel().WithCancellation(token).SelectMany(factory => LoadLauncherGames(factory, token)).ToList();
            if (checkPackages) AddClientGames(games, token);
            AddStoreGames(games, checkPackages, token);
            token.ThrowIfCancellationRequested();
            games.AddRange(LoadManualGames());
            games = games.OrderBy(game => game.gameName).ToList();

            if (isAdaptive) games.AddRange(Emulators);

            return games.Distinct(new GameLauncherItemEqualityComparer()).ToList();
        }

        public static void LaunchApp(string gameID, string appType, string launchcommand, string appLocation)
        {
            if (appType == "Exe")
            {
                if (File.Exists(appLocation))
                {
                    RunGame(appLocation);
                }

            }
            else
            {
                if (gameID != "")
                {
                    switch (appType)
                    {
                        case "Epic":
                        case "Epic Games":
                        case "Steam":
                            RunLaunchString(launchcommand);
                            break;
                        case "Battle.net":
                        case "Ubisoft Connect":
                        case "EA app":
                        case "Origin":
                        case "Rockstar Games":
                            Process.Start(ClientStartInfo(gameID, appType, launchcommand, appLocation))?.Dispose();
                            break;
                        case "GOG":
                        case "GOG Galaxy":
                            Run_CLI.RunCommand(" /command=runGame /gameId=" + gameID, false, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "GOG Galaxy", "GalaxyClient.exe"));

                            break;
                        case "Microsoft Store":
                            PackageManager pm = new PackageManager();
                            pm.FindPackageForUser(string.Empty, gameID).GetAppListEntries().First().LaunchAsync().AsTask().GetAwaiter().GetResult();
                            break;
                        default: break;
                    }
                }

            }

        }

        private static void RunGame(string command)
        {
            try
            {
                if (File.Exists(command))
                {

                    using Process? process = Process.Start(new ProcessStartInfo()
                    {
                        UseShellExecute = true,
                        FileName = Path.GetFullPath(command),
                        WorkingDirectory = Path.GetDirectoryName(command)
                    });
                }
            }
            catch (Exception ex)
            {
                Misc.DiagnosticLogger.LogError(ex, "Failed to launch game process");
            }
        }


        public static void RunLaunchString(string command)
        {

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo()
                {
                    UseShellExecute = true,
                    FileName = command
                };
                using Process? process = Process.Start(psi);

            }
            catch (Exception ex)
            {
                Misc.DiagnosticLogger.LogError(ex, "Failed to run launch string");
            }
        }

        private static ProcessStartInfo ClientStartInfo(string id, string client, string executable, string folder)
        {
            static ProcessStartInfo Protocol(string uri) => new(uri) { UseShellExecute = true };
            static ProcessStartInfo Launcher(string path) => new(path)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(path)
            };

            switch (client)
            {
                case "EA app" when id.Split(',').All(IsProductId):
                    return Protocol("origin2://game/launch/?offerIds=" + id);
                case "Origin" when IsProductId(id):
                    return Protocol("origin://launchgame/" + id);
                case "Ubisoft Connect" when uint.TryParse(id, out var product):
                    return Protocol($"uplay://launch/{product}/0");
                case "Battle.net" when IsProductId(id):
                    if (!Path.IsPathFullyQualified(executable) || !File.Exists(executable) ||
                        !Path.GetFileName(executable).Equals("Battle.net.exe", StringComparison.OrdinalIgnoreCase))
                        return Protocol("battlenet://" + id);
                    var battle = Launcher(executable);
                    battle.ArgumentList.Add("--exec=launch " + id);
                    return battle;
                case "Rockstar Games" when Path.IsPathFullyQualified(folder) && Directory.Exists(folder) &&
                    Path.IsPathFullyQualified(executable) && File.Exists(executable) &&
                    Path.GetFileName(executable).Equals("Launcher.exe", StringComparison.OrdinalIgnoreCase):
                    var rockstar = Launcher(executable);
                    rockstar.ArgumentList.Add("-launchTitleInFolder");
                    rockstar.ArgumentList.Add(folder);
                    return rockstar;
                default:
                    throw new InvalidOperationException(Services.LocalizationService.Get("Unable to open the link."));
            }
        }

        public class GameLauncherItemEqualityComparer : IEqualityComparer<GameLauncherItem>
        {
            public bool Equals(GameLauncherItem? x, GameLauncherItem? y)
            {
                if (x == null || y == null) return x == y;
                return x.gameID == y.gameID && x.gameName == y.gameName && x.appType == y.appType &&
                       (x.appType != "Manually added game" || string.Equals(x.exe, y.exe, StringComparison.OrdinalIgnoreCase));
            }

            public int GetHashCode(GameLauncherItem obj) => HashCode.Combine(obj.gameID, obj.gameName, obj.appType);
        }

    }
}
