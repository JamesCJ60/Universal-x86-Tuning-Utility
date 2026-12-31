using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.Services;
using static Universal_x86_Tuning_Utility.Services.LocalizationService;

namespace Universal_x86_Tuning_Utility.ViewModels;

public partial class GameDetailsViewModel : ObservableObject
{
    private readonly GameTile _tile;
    private AppliedPowerLimits _profile = AppliedPowerLimits.Empty;
    private string _preset = "Global";
    private long _nextCapacityRead;
    private double _wattHours;

    public GameLibraryEntry? Installed => _tile.Installed;
    public string Name => _tile.Name;
    public bool IsLibrary => Installed != null;
    public bool ShowAchievements => Installed?.Launcher is "Steam" or "Xbox" or "Game Pass" or "Microsoft Store" or "Epic" or "Epic Games" or "GOG" or "GOG Galaxy";
    public bool HasAchievements => ShowAchievements && (Achievements.Percent.HasValue || Achievements.Items.Count > 0 ||
        IsOnline && Achievements.ProfileUrl != null &&
        (Installed?.Launcher != "Steam" || Achievements.Total > 0 || Metadata.SteamAchievementCount > 0));
    public bool ShowHardware => Properties.Settings.Default.isTrack;
    public bool HasHardwareReadings => ShowHardware && Installed is { } game &&
        (game.Hardware.CpuPower.Samples > 0 || game.Hardware.GpuPower.Samples > 0 ||
         game.Hardware.CpuTemperature.Samples > 0 || game.Hardware.GpuTemperature.Samples > 0);
    public bool HasStatistics => HasHardwareReadings || Achievements.PlayTime.HasValue ||
        Installed is { } game && (game.PlayedSeconds > 0 || game.FramesPerSecond != "–" || game.FrameTime != "–");
    public string TrackingHint => ShowHardware ? "" : Get("Enable 'Track games' in Settings to use game presets and record performance.");
    public string Platform => Installed?.IsManual == true ? Get("Manually added game") : _tile.Source;
    public object Artwork => string.IsNullOrEmpty(Metadata.HeroUrl) ? _tile.Artwork : Metadata.HeroUrl;
    public object FallbackArtwork => _tile.Artwork;
    public string Description => Metadata.Description ?? Listing?.Description ?? "";
    public string Publisher => Metadata.Publisher ?? Listing?.Publisher ?? "";
    public string ReleaseDate => Metadata.ReleaseDate ?? Listing?.ReleaseDate ?? "";
    private string? SteamId => Installed?.Launcher == "Steam" ? Installed.Id : Listing?.SteamId;
    public int? Metacritic
    {
        get
        {
            var id = SteamId;
            if (Metadata.Metacritic is > 0 and <= 100 && (!GameMetadataService.ValidId(id) ||
                !GameMetadataService.ValidId(Metadata.SteamAppId) || id == Metadata.SteamAppId))
                return Metadata.Metacritic;
            return Listing?.Metacritic is > 0 and <= 100 ? Listing.Metacritic : null;
        }
    }
    public MetascoreBand? ScoreBand => GameMetadata.BandFor(Metacritic);
    public string? PublisherNews => !IsOnline ? null : Platform switch
    {
        "EA" or "EA app" or "Origin" => "https://www.ea.com/news",
        "Ubisoft" or "Ubisoft Connect" => "https://www.ubisoft.com/en-gb/news",
        "Rockstar" or "Rockstar Games" => "https://www.rockstargames.com/newswire/",
        "Battle.net" => "https://news.blizzard.com/en-gb",
        _ => null
    };
    public bool HasNews => Metadata.News.Count > 0 || PublisherNews != null;
    public string Progress => Achievements.Total.HasValue && Achievements.Unlocked.HasValue
        ? $"{Achievements.Unlocked} / {Achievements.Total}" : "";
    public string TimePlayed => Achievements.PlayTime is { } time ? Duration((long)time.TotalSeconds) : LocalTime;
    public string LocalTime => Installed?.PlayedSeconds > 0 ? Duration(Installed.PlayedSeconds) : "–";
    private static string Duration(long seconds) => Format("{0} h {1} min", seconds / 3600, seconds / 60 % 60);

    public string CpuPower => Reading(Installed?.Hardware.CpuPower, "W");
    public string GpuPower => Reading(Installed?.Hardware.GpuPower, "W");
    public string CpuTemperature => Reading(Installed?.Hardware.CpuTemperature, "°C");
    public string GpuTemperature => Reading(Installed?.Hardware.GpuTemperature, "°C");
    private static string Reading(GameAverage? metric, string unit) =>
        metric is { Samples: > 0, Value: > 0 } value ? $"{value.Value:0.#} {unit}" : "-";

    [ObservableProperty] private string _batteryRuntime = "";
    [ObservableProperty] private IReadOnlyList<string> _presets = Array.Empty<string>();
    [ObservableProperty] private bool _canSelectPreset;
    public string SelectedPreset
    {
        get => _preset;
        set
        {
            if (!CanSelectPreset || string.IsNullOrEmpty(value) || value == _preset || Installed == null) return;
            CanSelectPreset = false;
            _ = SavePresetAsync(Installed, value);
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PublisherNews), nameof(HasNews), nameof(HasAchievements))]
    [NotifyCanExecuteChangedFor(nameof(OpenLinkCommand))]
    private bool _isOnline = GameOfflineCache.NetworkAvailable;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private GameCompatibility? _compatibility;
    [ObservableProperty] private string _notice = "";
    public GameStoreGame? Listing => _tile.Listing;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Description), nameof(Publisher), nameof(ReleaseDate), nameof(Artwork), nameof(HasNews), nameof(Metacritic), nameof(ScoreBand), nameof(HasAchievements))]
    private GameMetadata _metadata = new();
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Progress), nameof(TimePlayed), nameof(HasStatistics), nameof(HasAchievements))]
    private GameAchievementSummary _achievements = GameAchievementSummary.Empty;

    public GameDetailsViewModel(GameTile tile)
    {
        _tile = tile;
        if (tile.Saved is { } saved) ShowSavedPrices(saved);
    }

    internal void ShowSavedPrices(DateTimeOffset saved)
    {
        if (Listing?.Offers.Any(offer => offer.Price.HasValue) == true)
            Notice = Format("Saved prices from {0:d}", saved.LocalDateTime);
    }

    internal void RefreshConnectivity(bool online)
    {
        IsOnline = online;
        if (!online) Busy = false;
    }

    internal void RefreshStatistics()
    {
        OnPropertyChanged(nameof(LocalTime));
        if (Achievements.PlayTime == null) OnPropertyChanged(nameof(TimePlayed));
        OnPropertyChanged(nameof(CpuPower));
        OnPropertyChanged(nameof(GpuPower));
        OnPropertyChanged(nameof(CpuTemperature));
        OnPropertyChanged(nameof(GpuTemperature));
        OnPropertyChanged(nameof(HasHardwareReadings));
        OnPropertyChanged(nameof(HasStatistics));
        RefreshRuntime();
    }

    internal GameCompatibility? GetPerformanceReport()
    {
        if (Compatibility is not { } report) return null;
        static string? PowerLimits(AppliedPowerLimits limits)
        {
            var cpu = limits.CpuWatts is > 0 ? $"CPU {limits.CpuWatts:0.##} W" : null;
            var gpu = limits.GpuWatts is > 0 ? $"GPU {limits.GpuWatts:0.##} W" : null;
            return cpu != null && gpu != null ? $"{cpu} · {gpu}" : cpu ?? gpu;
        }

        var active = PowerLimits(AppliedPowerLimits.Current);
        var preset = IsLibrary && ShowHardware && _preset != "Global" && !Properties.Settings.Default.isAdaptiveModeRunning
            ? PowerLimits(_profile) : null;
        return report with
        {
            ActivePowerLimits = active,
            PresetPowerLimits = preset != active ? preset : null
        };
    }

    internal void RefreshRuntime(bool capacityChanged = false)
    {
        if (Installed == null || !ShowHardware || Installed.Hardware == default)
        {
            BatteryRuntime = "";
            return;
        }
        if (capacityChanged || Environment.TickCount64 >= _nextCapacityRead)
        {
            _nextCapacityRead = Environment.TickCount64 + 15000;
            _wattHours = GameBatteryEstimate.RemainingWattHours();
        }
        if (_wattHours <= 0)
        {
            BatteryRuntime = "";
            return;
        }
        var active = GamePresetService.Active;
        var current = active == null ? "Global" : active.LocalizePresetName ? "PM - " + active.PresetName : active.PresetName;
        var limits = Properties.Settings.Default.isAdaptiveModeRunning || current == _preset
            ? AppliedPowerLimits.Current : _profile;
        int minutes = GameBatteryEstimate.Minutes(_wattHours, Installed.Hardware, limits);
        BatteryRuntime = minutes > 0 ? Duration(minutes * 60L) : "";
    }

    private async Task LoadPresetsAsync(GameLibraryEntry game, CancellationToken token)
    {
        var options = await Task.Run(() =>
        {
            var names = GamePresetService.GetNames();
            var selected = GamePresetService.GetPreset(game);
            if (!names.Contains(selected)) selected = "Global";
            return (names, selected, limits: AppliedPowerLimits.FromCommands(GamePresetService.GetCommands(selected)));
        }, token);
        token.ThrowIfCancellationRequested();
        Presets = options.names;
        _preset = options.selected;
        _profile = options.limits;
        OnPropertyChanged(nameof(SelectedPreset));
        RefreshRuntime();
        CanSelectPreset = ShowHardware;
    }

    private async Task SavePresetAsync(GameLibraryEntry game, string name)
    {
        try
        {
            var limits = await Task.Run(() => GamePresetService.SetPreset(game, name)
                ? AppliedPowerLimits.FromCommands(GamePresetService.GetCommands(name)) : null);
            if (limits == null) Notice = Get("Could not save the game preset.");
            else
            {
                Notice = "";
                _preset = name;
                _profile = limits;
                RefreshRuntime();
            }
        }
        catch (Exception error)
        {
            Serilog.Log.Warning(error, "Could not save the game preset");
            Notice = Get("Could not save the game preset.");
        }
        finally
        {
            OnPropertyChanged(nameof(SelectedPreset));
            CanSelectPreset = ShowHardware;
        }
    }

    internal async Task LoadAsync(CancellationToken token, GameStoreService.Catalogue? catalogue = null)
    {
        var presets = Installed == null ? Task.CompletedTask : LoadPresetsAsync(Installed, token);
        if (Installed?.IsManual == true)
        {
            await presets;
            return;
        }
        IsOnline = GameOfflineCache.NetworkAvailable;
        Busy = !_tile.Saved.HasValue && IsOnline;
        try
        {
            var initialId = SteamId;
            var key = GameMetadataService.ValidId(initialId)
                ? "steam\n" + initialId : $"metadata\n{Platform}\n{Installed?.Id}\n{Name}";
            var metadata = LoadMetadataAsync(key, initialId, token);
            var activity = Installed == null ? (Busy ? CompareAsync(catalogue, token) : Task.CompletedTask)
                : ShowAchievements ? LoadProgressAsync(Installed, metadata, token) : Task.CompletedTask;
            await Task.WhenAll(metadata, activity, presets);
            await SyncSteamMetadataAsync(key, initialId, token);
            if (IsOnline && Metadata.Requirements?.IsComplete != true)
                await SupplementRequirementsAsync(key, token);
        }
        finally
        {
            Busy = false;
            OpenLinkCommand.NotifyCanExecuteChanged();
        }
    }

    private async Task SupplementRequirementsAsync(string key, CancellationToken token)
    {
        var requirements = await GameStoreService.SupplementRequirementsAsync(Name, Platform, Listing?.Offers, Metadata.Requirements, token);
        token.ThrowIfCancellationRequested();
        if (requirements == null || requirements == Metadata.Requirements) return;

        await ShowAndCacheMetadataAsync(key, Metadata with { Requirements = requirements }, token);
    }

    private static async Task<GameMetadata?> ReadMetadataAsync(string key, string? steamId, CancellationToken token)
    {
        var saved = await GameOfflineCache.ReadAsync<GameMetadata>(key, token);
        token.ThrowIfCancellationRequested();
        if (saved?.News == null || saved.News.Any(item => item == null)) return null;
        if (saved.Requirements is { Minimum: null } or { Recommended: null }) saved = saved with { Requirements = null };
        if (GameMetadataService.ValidId(steamId) && saved.SteamAppId is { Length: > 0 } savedId && steamId != savedId) return null;
        return saved.Metacritic is <= 0 or > 100 ? saved with { Metacritic = null } : saved;
    }

    private async Task SyncSteamMetadataAsync(string originalKey, string? initialId, CancellationToken token)
    {
        var id = GameMetadataService.ValidId(SteamId) ? SteamId : Metadata.SteamAppId;
        if (id == null || !GameMetadataService.ValidId(id)) return;
        if (id == initialId && id == Metadata.SteamAppId && Metadata.Metacritic.HasValue) return;

        var key = "steam\n" + id;
        var saved = await ReadMetadataAsync(key, id, token);
        if (Installed == null && !GameMetadataService.ValidId(initialId) && Metadata.SteamAppId != id)
        {
            var steam = IsOnline && GameOfflineCache.NetworkAvailable
                ? await new GameMetadataService().GetDetailsAsync(Name, id, token)
                : new GameMetadata { SteamAppId = id };
            token.ThrowIfCancellationRequested();
            steam = MergeMetadata(steam, saved);
            var resolved = MergeMetadata(steam, Metadata);
            if (Metadata.SteamAppId == null && Metadata.News.Count > 0 && steam.News.Count > 0)
                resolved = resolved with
                {
                    News = steam.News.Concat(Metadata.News).OrderByDescending(item => item.Published)
                        .DistinctBy(item => item.Url).DistinctBy(item => item.Title, StringComparer.OrdinalIgnoreCase).Take(6).ToArray()
                };
            await ShowAndCacheMetadataAsync(originalKey, resolved with { Metacritic = resolved.Metacritic ?? Metacritic }, token);
            return;
        }
        var score = Metacritic ?? saved?.Metacritic;
        if (score == null && IsOnline && (initialId == id || Metadata.SteamAppId != id))
            score = await new GameMetadataService().GetMetacriticAsync(Name, id, useAppDetails: initialId != id, token);
        token.ThrowIfCancellationRequested();
        if (score is not (> 0 and <= 100)) return;

        if (Metacritic != score || Metadata.SteamAppId == id && Metadata.Metacritic != score)
        {
            if (Listing is { } game && game.Metacritic != score) _tile.Listing = game with { Metacritic = score };
            if (Metadata.SteamAppId == null || Metadata.SteamAppId == id)
                Metadata = Metadata with { SteamAppId = id, Metacritic = score };
            else
            {
                OnPropertyChanged(nameof(Metacritic));
                OnPropertyChanged(nameof(ScoreBand));
            }
        }
        if (saved?.Metacritic != score)
            await GameOfflineCache.SaveAsync(key, (saved ?? new GameMetadata()) with { SteamAppId = id, Metacritic = score });
    }

    private static GameMetadata MergeMetadata(GameMetadata current, GameMetadata? saved)
    {
        if (saved == null || saved.SteamAppId != null && current.SteamAppId != null && saved.SteamAppId != current.SteamAppId)
            return current;
        return current with
        {
            SteamAppId = current.SteamAppId ?? saved.SteamAppId,
            Description = current.Description ?? saved.Description,
            Publisher = current.Publisher ?? saved.Publisher,
            ReleaseDate = current.ReleaseDate ?? saved.ReleaseDate,
            Metacritic = current.Metacritic ?? saved.Metacritic,
            Requirements = current.Requirements?.Supplement(saved.Requirements) ?? saved.Requirements,
            SteamAchievementCount = current.SteamAchievementCount ?? saved.SteamAchievementCount,
            HeroUrl = current.Description == null && saved.HeroUrl != null ? saved.HeroUrl : current.HeroUrl ?? saved.HeroUrl,
            News = current.News.Count == 0 ? saved.News : current.News
        };
    }

    private async Task LoadMetadataAsync(string key, string? steamId, CancellationToken token)
    {
        var saved = await ReadMetadataAsync(key, steamId, token);
        if (saved != null)
        {
            Busy = false;
            await ShowMetadataAsync(saved, token);
            if (!GameOfflineCache.NetworkAvailable) return;
        }
        var service = new GameMetadataService();
        var metadata = Installed != null
            ? await service.GetDetailsAsync(Installed, token)
            : await service.GetDetailsAsync(Name, steamId, token, Platform);
        token.ThrowIfCancellationRequested();
        if (metadata.Description == null && metadata.Requirements == null && metadata.Publisher == null &&
            metadata.ReleaseDate == null && metadata.Metacritic == null && metadata.SteamAchievementCount == null && metadata.News.Count == 0)
        {
            if (saved == null) Metadata = metadata;
            return;
        }
        metadata = MergeMetadata(metadata, saved);
        if (Installed == null && GameMetadataService.ValidId(metadata.SteamAppId) && steamId != metadata.SteamAppId)
            metadata = MergeMetadata(metadata, await ReadMetadataAsync("steam\n" + metadata.SteamAppId, metadata.SteamAppId, token));
        await ShowAndCacheMetadataAsync(key, metadata, token);
    }

    private async Task ShowAndCacheMetadataAsync(string key, GameMetadata metadata, CancellationToken token)
    {
        var display = ShowMetadataAsync(metadata, token);
        await GameOfflineCache.SaveAsync(key, metadata);
        if (Installed == null && GameMetadataService.ValidId(metadata.SteamAppId) && key != "steam\n" + metadata.SteamAppId)
            await GameOfflineCache.SaveAsync("steam\n" + metadata.SteamAppId, metadata);
        await display;
    }

    private async Task ShowMetadataAsync(GameMetadata metadata, CancellationToken token)
    {
        var changed = Metadata.Requirements != metadata.Requirements;
        Metadata = metadata;
        if (Listing is { } game)
        {
            var resolved = (string.IsNullOrEmpty(game.SteamId) || game.SteamId == "0") &&
                uint.TryParse(metadata.SteamAppId, out var id) && id > 0 ? metadata.SteamAppId : game.SteamId;
            if (resolved != game.SteamId || Metacritic != game.Metacritic)
                _tile.Listing = game with { SteamId = resolved, Metacritic = Metacritic };
        }
        if (changed) await RefreshCompatibilityAsync(token);
    }

    internal async Task RefreshCompatibilityAsync(CancellationToken token)
    {
        var requirements = Metadata.Requirements;
        var compatibility = await GameCompatibility.EvaluateAsync(requirements, token);
        token.ThrowIfCancellationRequested();
        if (requirements == Metadata.Requirements) Compatibility = compatibility;
    }

    private sealed record CachedProgress(TimeSpan? PlayTime, IReadOnlyList<GameAchievement> Items,
        int? Total = null, int? Unlocked = null)
    {
        internal GameAchievementSummary Restore(GameAchievementSummary current, bool steam)
        {
            if (Items == null || Items.Any(item => item == null) ||
                Items.Count < current.Items.Count(item => item.HasUnlockState)) return current;
            var total = Total ?? Items.Count;
            if (total <= 0 || total < Items.Count || !steam && total < current.Total) return current;
            var earned = Items.Count(item => item.Unlocked);
            var known = Items.Count(item => item.HasUnlockState);
            var unlocked = Unlocked ?? (known == total ? earned : (int?)null);
            if (unlocked == null || unlocked < earned || total - unlocked < known - earned ||
                unlocked < current.Unlocked || earned < current.Items.Count(item => item.Unlocked)) return current;

            return current with { Items = Items.Count >= current.Items.Count ? Items : current.Items,
                Total = Math.Max(total, current.Total ?? 0), Unlocked = unlocked };
        }
    }

    private async Task LoadProgressAsync(GameLibraryEntry game, Task metadata, CancellationToken token)
    {
        var progress = await new GameAchievementService().LoadAsync(game, token);
        token.ThrowIfCancellationRequested();
        if (progress.ProfileUrl != null && game.Launcher is "Steam" or "Epic" or "Epic Games")
        {
            var key = $"progress\n{game.Id}\n{game.Name}\n{progress.ProfileUrl}";
            var steam = game.Launcher == "Steam";
            if (steam)
            {
                Achievements = progress;
                await metadata;
                token.ThrowIfCancellationRequested();
                progress = progress.WithSteamTotal(Metadata.SteamAchievementCount);
            }
            var complete = progress.IsComplete;
            var played = progress.PlayTime;

            if (!complete || played == null)
            {
                var cached = await GameOfflineCache.ReadAsync<CachedProgress>(key, token);
                token.ThrowIfCancellationRequested();
                if (played == null && cached?.PlayTime is { } time && time >= TimeSpan.Zero)
                    progress = progress with { PlayTime = time };
                if (!complete)
                {
                    if (cached == null && await GameOfflineCache.ReadAsync<GameAchievement[]>(key, token) is { } legacy)
                        cached = new CachedProgress(null, legacy);
                    if (cached != null) progress = cached.Restore(progress, steam);
                }
            }
            token.ThrowIfCancellationRequested();
            if (!complete && steam)
            {
                Achievements = progress;
                if ((Metadata.SteamAchievementCount != 0 || progress.Total > 0 || progress.Items.Count > 0) &&
                    GameOfflineCache.NetworkAvailable)
                    progress = await GameAchievementService.SteamProfileAsync(progress, token);
            }
            token.ThrowIfCancellationRequested();
            if (progress.IsComplete || steam && progress.Percent.HasValue || played.HasValue && progress.Items.Count == 0 && progress.Total == null)
                await GameOfflineCache.SaveAsync(key, new CachedProgress(progress.PlayTime, progress.Items, progress.Total, progress.Unlocked));
            token.ThrowIfCancellationRequested();
        }
        Achievements = progress;
    }

    private void OnTileChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(GameTile.Listing)) return;
        OnPropertyChanged(nameof(Listing));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(Publisher));
        OnPropertyChanged(nameof(ReleaseDate));
        OnPropertyChanged(nameof(Metacritic));
        OnPropertyChanged(nameof(ScoreBand));
        OnPropertyChanged(nameof(Platform));
        OnPropertyChanged(nameof(PublisherNews));
        OnPropertyChanged(nameof(HasNews));
        OnPropertyChanged(nameof(Artwork));
        OnPropertyChanged(nameof(FallbackArtwork));
    }

    private async Task CompareAsync(GameStoreService.Catalogue? catalogue, CancellationToken token)
    {
        _tile.PropertyChanged += OnTileChanged;
        try
        {
            if (_tile.PriceTask is { } pending) await pending.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            if (!IsOnline || !GameOfflineCache.NetworkAvailable) return;
            await _tile.ComparePricesAsync(catalogue, token);
            token.ThrowIfCancellationRequested();
            if (!IsOnline || !GameOfflineCache.NetworkAvailable) return;
            var game = await GameStoreService.AddDescriptionAsync(Listing!, token);
            token.ThrowIfCancellationRequested();
            _tile.Listing = game with { SteamId = Listing!.SteamId, Metacritic = Metacritic ?? game.Metacritic };
        }
        finally { _tile.PropertyChanged -= OnTileChanged; }
    }

    private bool CanOpenLink() => IsOnline;

    [RelayCommand(CanExecute = nameof(CanOpenLink))]
    private void OpenLink(string? link)
    {
        if (!IsOnline || !GameOfflineCache.NetworkAvailable ||
            !Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return;
        try
        {
            using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Notice = Get("Unable to open the link.");
        }
    }
}
