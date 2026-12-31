using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Windows.Networking.Connectivity;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.Services;
using static Universal_x86_Tuning_Utility.Services.LocalizationService;

namespace Universal_x86_Tuning_Utility.ViewModels;

public sealed partial class GameTile : ObservableObject
{
    public GameTile(GameLibraryEntry? installed, GameStoreGame? listing)
    {
        Installed = installed;
        _listing = listing;
    }

    public GameLibraryEntry? Installed { get; }
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Offer), nameof(Source), nameof(Price))]
    private GameStoreGame? _listing;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Offer), nameof(Source), nameof(Price))]
    private string? _shop;
    internal CancellationTokenSource? PriceCheck { get; set; }
    internal Task? PriceTask { get; set; }
    internal bool PricesChecked { get; private set; }
    internal DateTimeOffset? Saved { get; init; }

    partial void OnListingChanged(GameStoreGame? oldValue, GameStoreGame? newValue)
    {
        if (oldValue?.Name != newValue?.Name) OnPropertyChanged(nameof(Name));
        if (oldValue?.ImageUrl != newValue?.ImageUrl || oldValue?.SteamId != newValue?.SteamId || oldValue?.Name != newValue?.Name)
            OnPropertyChanged(nameof(Artwork));
    }

    public string Name => Installed?.Name ?? Listing!.Name;
    public object Artwork => (object?)Installed ?? (Listing!.ImageUrl.Length == 0 ? Listing : Listing.ImageUrl);
    public GameStoreOffer? Offer => Listing?.Best;
    public string Source => Installed?.Launcher ?? Offer?.Store ?? Shop ?? Listing?.Offers.FirstOrDefault()?.Store ?? "";
    public string Price => Listing?.PriceText is { Length: > 0 } price ? price : Saved.HasValue ? "" : Get("View in store");

    internal async Task ComparePricesAsync(GameStoreService.Catalogue? catalogue, CancellationToken token)
    {
        if (Saved.HasValue || PricesChecked || Listing is not { } game || !GameOfflineCache.NetworkAvailable) return;
        var progress = new Progress<GameStoreGame>(match =>
        {
            if (token.IsCancellationRequested || PricesChecked || Listing is not { } current) return;
            if (current.Best?.Price <= match.Best?.Price && (!match.GamePass || current.GamePass)) return;
            Listing = GameStoreService.Merge(current, match);
        });
        var comparison = new GameStoreService.Comparison(game, true, catalogue, progress);
        var result = await Task.Run(() => GameStoreService.CompareAsync(comparison, token), token);
        token.ThrowIfCancellationRequested();
        PricesChecked = true;
        Listing = Listing == game ? result.Games[0] : GameStoreService.Merge(Listing!, result.Games[0]);
    }
}

public partial class GamesViewModel : PageViewModel
{
    private readonly IGameLibraryService _library;
    private readonly IUserInteractionService _interaction;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly List<GameLibraryEntry> _games = new();
    private readonly List<GameTile> _listings = new();
    private GameStoreService.Catalogue? _catalogue;
    private string? _storeKey;
    private bool _savePending;
    private DateTimeOffset _storeDate;
    private bool _online;
    private bool _hasSavedCatalogue;
    private bool _refreshOnBack;
    private bool _hasMore;
    private CancellationTokenSource? _request;
    private bool _libraryLoaded;
    private double _width = 900;
    private string _lastSearch = "";

    [ObservableProperty] private IReadOnlyList<GameTile[]> _rows = Array.Empty<GameTile[]>();
    [ObservableProperty] private int _columns = 5;
    [ObservableProperty] private int _count;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _loadingMore;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyMessage))]
    private string _notice = "";
    public string EmptyMessage => Notice.Length > 0 ? Notice : Get("No matching games");
    [ObservableProperty] private string _country = "";
    [ObservableProperty] private GameDetailsViewModel? _detail;
    [ObservableProperty] private int _tab;
    [ObservableProperty] private string _libraryQuery = "";
    [ObservableProperty] private string _storeQuery = "";
    [ObservableProperty] private string[] _platforms = Array.Empty<string>();
    [ObservableProperty] private int _platform;
    [ObservableProperty] private int _sort;
    [ObservableProperty] private GameStoreSection _section;
    [ObservableProperty] private int _shop;

    public GamesViewModel(IGameLibraryService library, IUserInteractionService interaction)
    {
        _library = library;
        _interaction = interaction;
    }

    protected override void OnActivated()
    {
        GamePerformanceTrackingService.StatisticsUpdated -= OnStatisticsUpdated;
        GamePerformanceTrackingService.StatisticsUpdated += OnStatisticsUpdated;
        _online = GameOfflineCache.NetworkAvailable;
        NetworkInformation.NetworkStatusChanged -= OnNetworkChanged;
        NetworkInformation.NetworkStatusChanged += OnNetworkChanged;
        Reload();
    }

    protected override void OnDeactivated()
    {
        GamePerformanceTrackingService.StatisticsUpdated -= OnStatisticsUpdated;
        NetworkInformation.NetworkStatusChanged -= OnNetworkChanged;
        CancelRequest();
        Detail = null;
        Rows = Array.Empty<GameTile[]>();
        Platforms = Array.Empty<string>();
        Platform = 0;
        _games.Clear();
        _libraryLoaded = false;
        ClearStore();
        Count = 0;
        Notice = "";
    }

    private void OnNetworkChanged(object sender) =>
        _dispatcher.BeginInvoke(RefreshConnectivity);

    internal void RefreshConnectivity()
    {
        if (!IsActive) return;
        var online = GameOfflineCache.NetworkAvailable;
        if (_online == online) return;
        _online = online;
        Detail?.RefreshConnectivity(online);
        if (Tab != 1) return;
        _refreshOnBack = online && Detail != null;
        if (online)
        {
            if (Detail == null && StoreQuery.Trim() == _lastSearch) Reload();
            return;
        }
        _hasMore = false;
        if (_listings.Count == 0)
        {
            if (Detail == null) Reload();
            return;
        }
        if (Detail == null) CancelRequest();
        var saved = _listings[0].Saved ?? _storeDate;
        if (_listings.Any(tile => tile.Listing!.Offers.Any(offer => offer.Price.HasValue)))
            Notice = Format("Saved prices from {0:d}", saved.LocalDateTime);
        Detail?.ShowSavedPrices(saved);
    }

    private void OnStatisticsUpdated(string name, GameData data)
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (!IsActive) return;
            foreach (var game in _games)
            {
                if (game.Name != name) continue;
                GameLibraryService.ApplyStatistics(game, data);
                if (Detail?.Installed == game) Detail.RefreshStatistics();
            }
        });
    }

    partial void OnDetailChanged(GameDetailsViewModel? oldValue, GameDetailsViewModel? newValue)
    {
        if (oldValue != null) SystemEvents.DisplaySettingsChanged -= OnDisplayChanged;
        if (newValue != null) SystemEvents.DisplaySettingsChanged += OnDisplayChanged;
        if (oldValue?.Installed != null)
        {
            SystemEvents.PowerModeChanged -= OnPowerChanged;
            LastAppliedSettingsService.Changed -= OnPresetChanged;
        }
        if (newValue is { Installed: not null, ShowHardware: true })
        {
            SystemEvents.PowerModeChanged += OnPowerChanged;
            LastAppliedSettingsService.Changed += OnPresetChanged;
        }
    }

    private void OnDisplayChanged(object? sender, EventArgs args) =>
        _dispatcher.BeginInvoke(() => Detail?.RefreshCompatibilityAsync(CancellationToken.None));

    private void OnPowerChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (args.Mode != PowerModes.Suspend) _dispatcher.BeginInvoke(() => Detail?.RefreshRuntime(capacityChanged: true));
    }

    private void OnPresetChanged(object? sender, EventArgs args) => _dispatcher.BeginInvoke(() => Detail?.RefreshRuntime());

    partial void OnTabChanged(int value)
    {
        if (!IsActive || value < 0) return;
        CancelRequest();
        Detail = null;
        Notice = "";
        ClearStore();
        SetWidth(_width);
        if (Tab == 0 && _libraryLoaded) Filter();
        else
        {
            Rows = Array.Empty<GameTile[]>();
            Count = 0;
            Reload();
        }
    }

    partial void OnLibraryQueryChanged(string value) => Filter();
    partial void OnPlatformChanged(int value) => Filter();
    partial void OnSortChanged(int value) => Filter();
    partial void OnShopChanged(int value)
    {
        if (IsActive && Tab == 1 && value >= 0) Reload();
    }

    partial void OnSectionChanged(GameStoreSection value)
    {
        if (!IsActive || Tab != 1) return;
        _lastSearch = "";
        StoreQuery = "";
        if (Shop != 0) Shop = 0;
        else Reload();
    }

    partial void OnStoreQueryChanged(string value)
    {
        if (IsActive && Tab == 1 && string.IsNullOrWhiteSpace(value) && _lastSearch.Length > 0)
            Reload();
    }

    public void SetWidth(double width)
    {
        _width = width;
        int columns = Math.Max(1, (int)((width - 28) / 210));
        if (columns == Columns) return;
        Columns = columns;
        Filter();
    }

    private void Filter()
    {
        if (!IsActive) return;
        IEnumerable<GameTile> tiles;
        if (Tab == 0)
        {
            var query = LibraryQuery.Trim();
            var games = _games.Where(game => game.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase));
            if (Platform > 0 && Platform < Platforms.Length)
                games = games.Where(game => game.Launcher == Platforms[Platform]);
            if (Sort == 1) games = games.OrderByDescending(game => game.PlayedSeconds);
            tiles = games.Select(game => new GameTile(game, null));
        }
        else tiles = _listings;
        var rows = tiles.Chunk(Columns).ToArray();
        Count = rows.Sum(row => row.Length);
        Rows = Tab == 0 ? rows : new ObservableCollection<GameTile[]>(rows);
    }

    private void ClearStore()
    {
        if (_savePending) SaveStore();
        _listings.Clear();
        _catalogue = null;
        _storeKey = null;
        _hasSavedCatalogue = false;
        _refreshOnBack = false;
        _hasMore = false;
    }

    private void SaveStore()
    {
        _savePending = false;
        if (_storeKey == null || _listings.Count == 0 || _listings[0].Saved.HasValue) return;
        var games = _listings.Take(300).Select(tile => tile.Listing!).ToArray();
        _ = GameOfflineCache.SaveAsync(_storeKey, new GameOfflineCache.Catalogue(_storeDate, games));
    }

    private async Task QueueSaveAsync()
    {
        if (_savePending || _catalogue == null) return;
        var catalogue = _catalogue;
        _savePending = true;
        await Task.Delay(750);
        if (_savePending && _catalogue == catalogue) SaveStore();
    }

    private async Task<bool> RestoreStoreAsync(string key, bool filter, CancellationToken token)
    {
        var saved = await GameOfflineCache.ReadAsync<GameOfflineCache.Catalogue>(key, token);
        token.ThrowIfCancellationRequested();
        if (saved?.Games is not { Length: <= 300 } || saved.Saved == default) return false;
        var shop = _catalogue?.Shop;
        var query = filter ? GameStoreService.TitleKey(_lastSearch) : "";
        bool valid = saved.Games.Length == 0;
        foreach (var game in saved.Games)
        {
            if (game is not { Name.Length: > 0 and <= 512, Offers.Count: > 0, ImageUrl: not null, SteamId: not null } ||
                game.Offers.Any(offer => offer?.Currency == null || offer.Store == null || offer.Id == null || offer.Price < 0)) continue;
            valid = true;
            if (filter && (shop != null && !game.Offers.Any(offer => offer.Store == shop) ||
                !game.Name.Contains(_lastSearch, StringComparison.CurrentCultureIgnoreCase) &&
                (query.Length == 0 || !GameStoreService.TitleKey(game.Name).Contains(query, StringComparison.Ordinal)))) continue;
            _listings.Add(new GameTile(null, game) { Shop = shop, Saved = saved.Saved });
        }
        return valid;
    }

    private async Task LoadStoreAsync(CancellationToken token)
    {
        var section = $"store\n{Section}\n";
        var query = _lastSearch.ToUpperInvariant();
        var key = _storeKey = section + Shop + "\n" + query;
        _hasSavedCatalogue = await RestoreStoreAsync(key, false, token);
        if (!_hasSavedCatalogue)
        {
            if (Shop > 0 && query.Length > 0)
            {
                _hasSavedCatalogue = await RestoreStoreAsync(section + "0\n" + query, true, token);
                if (_listings.Count == 0)
                    _hasSavedCatalogue |= await RestoreStoreAsync(section + Shop + "\n", true, token);
            }
            if (_listings.Count == 0 && (Shop > 0 || query.Length > 0))
                _hasSavedCatalogue |= await RestoreStoreAsync(section + "0\n", true, token);
        }
        Country = RegionInfo.CurrentRegion.TwoLetterISORegionName;
        if (_listings.Count > 0)
        {
            if (_listings.Any(tile => tile.Listing!.Offers.Any(offer => offer.Price.HasValue)))
                Notice = Format("Saved prices from {0:d}", _listings[0].Saved!.Value.LocalDateTime);
            IsLoading = false;
            Filter();
        }
        if (GameOfflineCache.NetworkAvailable) await LoadStorePageAsync(token);
        else if (!_hasSavedCatalogue) Notice = Get("Connect to the internet to browse games.");
    }

    private void AppendGames(IReadOnlyList<GameStoreGame> games)
    {
        var previous = _listings.Count;
        var byTitle = _listings.ToLookup(tile => GameStoreService.TitleKey(tile.Name));
        foreach (var game in games)
        {
            var sameTitle = byTitle[GameStoreService.TitleKey(game.Name)];
            var match = sameTitle.FirstOrDefault(tile => tile.Listing!.Offers.Any(old =>
                game.Offers.Any(next => old.Store == next.Store && old.Id == next.Id)));
            if (match == null && sameTitle.Count() == 1 && !sameTitle.First().Listing!.Offers.Any(old =>
                game.Offers.Any(next => old.Store == next.Store))) match = sameTitle.First();
            if (match == null)
                _listings.Add(new GameTile(null, game) { Shop = _catalogue?.Shop });
            else
                match.Listing = match.PricesChecked
                    ? GameStoreService.Merge(game, match.Listing!) with { Name = match.Name }
                    : GameStoreService.Merge(match.Listing!, game);
        }
        if (Rows is not ObservableCollection<GameTile[]> rows || previous == 0)
        {
            Filter();
            return;
        }
        for (int i = previous / Columns; i * Columns < _listings.Count; i++)
        {
            var row = _listings.Skip(i * Columns).Take(Columns).ToArray();
            if (i < rows.Count) rows[i] = row;
            else rows.Add(row);
        }
        Count = _listings.Count;
    }

    internal void LoadMore()
    {
        if (!IsActive || Tab != 1 || Detail != null || !_hasMore || _request != null || !GameOfflineCache.NetworkAvailable) return;
        StartRequest(LoadStorePageAsync, append: true);
    }

    private async Task LoadStorePageAsync(CancellationToken token)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var excluded = _catalogue?.ExcludedTitles.Count ?? 0;
            var result = await GameStoreService.SearchAsync(_lastSearch, token, Section, _catalogue);
            token.ThrowIfCancellationRequested();
            if (result.Games.Count == 0 && result.UnavailableStores.Count != 0 && (_listings.Count == 0 || _listings[0].Saved.HasValue))
            {
                if (!_hasSavedCatalogue) Notice = Get("Connect to the internet to browse games.");
                return;
            }
            if (_listings.Count > 0 && _listings[0].Saved.HasValue)
            {
                if (result.UnavailableStores.Count > 0 && _listings.Any(tile => tile.Listing!.Offers.Any(offer =>
                    result.UnavailableStores.Contains(offer.Store) || offer.GamePass && result.UnavailableStores.Contains("PC Game Pass"))))
                    _storeKey = null;
                _listings.Clear();
                Notice = "";
            }
            Country = result.Country;
            _hasMore = result.HasMore;
            if (_catalogue != null && _catalogue.ExcludedTitles.Count > excluded)
            {
                var removed = _listings.RemoveAll(tile =>
                {
                    if (!_catalogue.ExcludedTitles.Contains(GameStoreService.TitleKey(tile.Name))) return false;
                    CancelPriceCheck(tile);
                    return true;
                });
                if (removed > 0) Filter();
            }
            var count = _listings.Count;
            if (count == 0) _storeDate = DateTimeOffset.Now;
            AppendGames(result.Games);
            if (result.Games.Count > 0) SaveStore();
            else if (Count == 0 && !_hasMore && _hasSavedCatalogue && _storeKey != null)
                await GameOfflineCache.SaveAsync(_storeKey, new GameOfflineCache.Catalogue(_storeDate, Array.Empty<GameStoreGame>()));
            if (!_hasMore || Count > count) return;
        }
        _hasMore = false;
    }

    internal void CheckPrice(GameTile tile)
    {
        if (!IsActive || Tab != 1 || Detail != null || tile.PriceCheck != null || tile.PricesChecked || tile.Saved.HasValue ||
            tile.Listing == null || _catalogue is not { } catalogue) return;

        var check = tile.PriceCheck = new CancellationTokenSource();
        tile.PriceTask = RunCommandAsync(async () =>
        {
            try
            {
                await Task.Delay(140, check.Token);
                await tile.ComparePricesAsync(catalogue, check.Token);
                if (tile.PricesChecked) _ = QueueSaveAsync();
            }
            catch (OperationCanceledException) when (check.IsCancellationRequested) { }
            finally
            {
                if (tile.PriceCheck == check)
                {
                    tile.PriceCheck = null;
                    tile.PriceTask = null;
                }
                check.Dispose();
            }
        });
    }

    internal static void CancelPriceCheck(GameTile tile)
    {
        tile.PriceCheck?.Cancel();
        tile.PriceCheck = null;
        tile.PriceTask = null;
    }

    private void CancelRequest(GameTile? keep = null)
    {
        foreach (var tile in _listings)
            if (tile != keep) CancelPriceCheck(tile);
        _request?.Cancel();
        _request = null;
        IsLoading = false;
        LoadingMore = false;
    }

    private void StartRequest(Func<CancellationToken, Task> load, bool append = false, GameTile? keep = null)
    {
        if (!append) CancelRequest(keep);
        LoadingMore = append;
        var request = _request = new CancellationTokenSource();
        _ = RunCommandAsync(async () =>
        {
            try { await load(request.Token); }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!request.IsCancellationRequested)
                {
                    if (Detail != null) Detail.Notice = Get("Unable to load games. Please try again.");
                    else Notice = Get("Unable to load games. Please try again.");
                    Serilog.Log.Warning(error, "Could not load games");
                }
            }
            finally
            {
                if (_request == request)
                {
                    _request = null;
                    IsLoading = false;
                    LoadingMore = false;
                }
                request.Dispose();
            }
        });
    }

    [RelayCommand]
    private void Reload()
    {
        if (!IsActive || Detail != null) return;
        _online = GameOfflineCache.NetworkAvailable;
        Notice = "";
        StartRequest(async token =>
        {
            IsLoading = true;
            if (Tab == 0)
            {
                var games = await _library.LoadAsync(token);
                token.ThrowIfCancellationRequested();
                _games.Clear();
                _games.AddRange(games);
                UpdatePlatforms();
                _libraryLoaded = true;
                Filter();
            }
            else
            {
                _lastSearch = StoreQuery.Trim();
                ClearStore();
                _catalogue = new GameStoreService.Catalogue
                {
                    Shop = Shop switch
                    {
                        1 => "Steam", 2 => "Epic Games", 3 => "GOG", 4 => "Microsoft Store",
                        5 => "EA", 6 => "Ubisoft", 7 => "Rockstar", 8 => "Battle.net", _ => null
                    }
                };
                Filter();
                await Task.Delay(120, token);
                await LoadStoreAsync(token);
            }
        });
    }

    private void UpdatePlatforms()
    {
        var selected = Platforms.ElementAtOrDefault(Platform);
        Platforms = _games.Select(game => game.Launcher).Distinct().Order().Prepend(Get("All platforms")).ToArray();
        Platform = Math.Max(0, Array.IndexOf(Platforms, selected));
    }

    [RelayCommand]
    private void AddGame()
    {
        if (!IsActive || IsLoading || Tab != 0) return;
        var path = _interaction.SelectGameExecutable();
        if (path == null) return;
        try
        {
            var entry = _library.AddExecutable(path);
            _games.RemoveAll(game => string.Equals(game.Executable, path, StringComparison.OrdinalIgnoreCase));
            _games.Add(entry);
            _games.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.CurrentCultureIgnoreCase));
            UpdatePlatforms();
            LibraryQuery = "";
            Platform = 0;
            Filter();
            OpenGame(new GameTile(entry, null));
        }
        catch (Exception error) { _interaction.ShowError(error.Message); }
    }

    [RelayCommand]
    private void OpenGame(GameTile tile)
    {
        if (!IsActive || tile == null) return;
        _online = GameOfflineCache.NetworkAvailable;
        var detail = Detail = new GameDetailsViewModel(tile);
        if (tile.Listing != null && !tile.Saved.HasValue && !_online)
        {
            detail.ShowSavedPrices(_storeDate);
            if (detail.Notice.Length > 0) Notice = detail.Notice;
        }
        StartRequest(async token =>
        {
            await detail.LoadAsync(token, _catalogue);
            if (!token.IsCancellationRequested && tile.Listing != null && !tile.Saved.HasValue) SaveStore();
        }, keep: tile);
    }

    [RelayCommand]
    private void Back()
    {
        if (Detail == null) return;
        CancelRequest();
        if (!Detail.IsLibrary && _savePending) SaveStore();
        Detail = null;
        if (_refreshOnBack && StoreQuery.Trim() == _lastSearch) Reload();
        _refreshOnBack = false;
    }

    [RelayCommand]
    private Task LaunchAsync(GameLibraryEntry? game) => RunCommandAsync(async () =>
    {
        if (game == null) return;
        await _library.LaunchAsync(game);
        _interaction.Notify(Format("Launching {0}", game.Name), Get("This should only take a few moments!"));
    });
}
