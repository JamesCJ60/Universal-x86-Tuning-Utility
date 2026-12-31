using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    internal static readonly string UserAgent = $"UXTU/{App.VersionNumber}";
    private const string Steam = "Steam", Epic = "Epic Games", Gog = "GOG", Microsoft = "Microsoft Store", Pass = "PC Game Pass";
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(15)
    })
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 6 * 1024 * 1024
    };

    internal sealed class Catalogue
    {
        internal int Page { get; set; }
        internal string? Shop { get; init; }
        internal string[]? PassIds { get; set; }
        internal string[]? MicrosoftIds { get; set; }
        internal bool SteamFeatured { get; set; }
        internal HashSet<string> ExcludedTitles { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, string> LastPages { get; } = new();
        internal SemaphoreSlim MembershipSlot { get; } = new(1);
        internal SemaphoreSlim EaCatalogueSlot { get; } = new(1);
        internal Listing[]? EaGames { get; set; }
        internal IReadOnlyDictionary<string, SemaphoreSlim> PriceSlots { get; } =
            new[] { Steam, Gog, Epic, Microsoft, Ea, Ubisoft, Rockstar, BattleNet }
                .ToDictionary(store => store, _ => new SemaphoreSlim(2));
    }

    internal sealed record Comparison(GameStoreGame Game, bool PricesOnly, Catalogue? Grid = null,
        IProgress<GameStoreGame>? Progress = null);

    private sealed record Request(string Term, GameStoreSection Section, CancellationToken Token)
    {
        public Catalogue? Catalogue { get; init; }
        public Comparison? Comparison { get; init; }
        public int Page { get; init; }
        public bool Comparing { get; init; }
        public bool PricesOnly => Comparison?.PricesOnly == true;
        public GameStoreOffer? ExistingOffer(string store) => Comparison?.Game.Offers.FirstOrDefault(offer => offer.Store == store);
        public string Country => RegionInfo.CurrentRegion.TwoLetterISORegionName;
        public string Currency => RegionInfo.CurrentRegion.ISOCurrencySymbol;
        public string Query => Uri.EscapeDataString(Term);
        public bool Browse => Term.Length == 0;
    }

    internal sealed record Listing(string Name, GameStoreOffer Offer, string Image,
        string Description = "", string Publisher = "", string ReleaseDate = "", bool Explicit = false)
    {
        internal int? Metacritic { get; init; }
    }

    private static bool ExplicitTitle(string title) => Regex.IsMatch(
        WebUtility.HtmlDecode(title).Normalize(NormalizationForm.FormKC).Replace('_', ' '),
        @"\b(?:nsfw|hentai\w*|eroge|porn(?:o|ography|ographic)?|sex[ -](?:simulator|game|adventure|with)|adults?[ -]only|explicit[ -]sex(?:ual)?|erotica?|xxx[ -](?:edition|game))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static bool ExplicitProduct(JsonElement product, bool steam = false)
    {
        if (At(product, "isAdultOnly").ValueKind == JsonValueKind.True ||
            At(product, "isNsfw").ValueKind == JsonValueKind.True ||
            At(product, "nsfw").ValueKind == JsonValueKind.True) return true;
        if (steam)
        {
            var descriptors = At(product, "content_descriptors");
            if (descriptors.ValueKind == JsonValueKind.Object) descriptors = At(descriptors, "ids");
            if (Items(descriptors).Concat(Items(At(product, "content_descriptorids"))).Any(id => id.ToString() is "3" or "4"))
                return true;
        }
        foreach (var tag in Items(At(product, "tags")))
        {
            var value = tag.ValueKind == JsonValueKind.Object
                ? First(Text(tag, "slug"), Text(tag, "name"), Text(tag, "tagName"), Text(tag, "id")) : tag.ToString();
            if (steam && (value == "9130" || Text(tag, "id") == "9130")) return true;
            if (TitleKey(value) is "NSFW" or "HENTAI" or "EROGE" or "EROTICA" or "EROTIC" or "PORNOGRAPHY"
                or "ADULTSONLY" or "ADULTONLY" or "ADULTSONLYSEXUALCONTENT" or "EXPLICITSEXUALCONTENT") return true;
        }
        return false;
    }

    public static Task<GameStoreResults> SearchAsync(string query, CancellationToken cancellationToken,
        GameStoreSection section = GameStoreSection.Highlights) => SearchAsync(query, cancellationToken, section, new Catalogue());

    internal static async Task<GameStoreResults> SearchAsync(string query, CancellationToken cancellationToken,
        GameStoreSection section, Catalogue? catalogue, Comparison? comparison = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = new Request(query.Trim(), section, cancellationToken)
        {
            Page = catalogue?.Page ?? 0,
            Catalogue = catalogue,
            Comparing = catalogue == null,
            Comparison = comparison
        };
        var failed = new List<string>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (comparison?.Grid == null) limit.CancelAfter(TimeSpan.FromSeconds(10));
        var bounded = request with { Token = limit.Token };
        var searchKey = TitleKey(request.Term);
        var topSellers = section == GameStoreSection.TopSellers;

        async Task<Listing[]> Load(string store, Func<Request, Task<Listing[]>> fetch)
        {
            if (catalogue?.Shop != null && catalogue.Shop != store) return Array.Empty<Listing>();
            if (catalogue?.LastPages.GetValueOrDefault(store) == "") return Array.Empty<Listing>();
            var existing = request.ExistingOffer(store);
            if (request.PricesOnly && existing?.Price != null && existing.Currency == request.Currency &&
                store is not (Ea or Rockstar or BattleNet))
                return Array.Empty<Listing>();
            var slots = comparison?.Grid?.PriceSlots[store];
            if (slots != null) await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var budget = slots == null ? null : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                budget?.CancelAfter(TimeSpan.FromSeconds(8));
                var source = budget == null ? bounded : request with { Token = budget.Token };
                if (topSellers && store is (Microsoft or Ubisoft)) source = source with { Term = "" };
                var rows = await fetch(source).ConfigureAwait(false);
                if (comparison == null) return rows;
                var matches = rows.Where(row => TitleKey(row.Name) == searchKey &&
                        (existing == null || row.Offer.Id == existing.Id))
                    .DistinctBy(row => row.Offer.Id).Take(2).ToArray();
                if (matches.Length != 1) return Array.Empty<Listing>();
                var match = matches[0];
                if (!match.Explicit && !ExplicitTitle(match.Name) && (match.Offer.GamePass ||
                    match.Offer.Price.HasValue && match.Offer.Currency == request.Currency))
                    comparison.Progress?.Report(Combine(matches));
                return matches;
            }
            catch (Exception error) when (Recoverable(error, cancellationToken))
            {
                lock (failed) failed.Add(store);
                return Array.Empty<Listing>();
            }
            finally { slots?.Release(); }
        }

        var tasks = new Dictionary<string, Task<Listing[]>>();
        if (section != GameStoreSection.GamePass || !request.Browse)
        {
            tasks.Add(Steam, Load(Steam, SteamAsync));
            tasks.Add(Gog, Load(Gog, GogAsync));
            if (!topSellers) tasks.Add(Epic, Load(Epic, EpicAsync));
        }
        tasks.Add(Microsoft, Load(Microsoft, r => MicrosoftAsync(r, failed)));
        if (section != GameStoreSection.GamePass)
        {
            if (!topSellers) tasks.Add(Ea, Load(Ea, EaAsync));
            tasks.Add(Ubisoft, Load(Ubisoft, UbisoftAsync));
            if (!topSellers)
            {
                tasks.Add(Rockstar, Load(Rockstar, RockstarAsync));
                tasks.Add(BattleNet, Load(BattleNet, BattleNetAsync));
            }
        }

        var results = await Task.WhenAll(tasks.Values).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (catalogue != null)
        {
            foreach (var (store, task) in tasks)
            {
                if (failed.Contains(store)) continue;
                var ids = string.Join(",", task.Result.Select(row => row.Offer.Id));
                catalogue.LastPages[store] = ids == catalogue.LastPages.GetValueOrDefault(store) ? "" : ids;
            }
            catalogue.Page++;
        }
        var excluded = catalogue?.ExcludedTitles ?? new HashSet<string>(StringComparer.Ordinal);
        var listings = results.SelectMany(rows => rows.Select((row, rank) => (row, rank)))
            .OrderBy(result => result.rank)
            .Select(result => result.row)
            .Where(row => row.Name.Length is > 0 and <= 512)
            .ToArray();
        foreach (var row in listings)
            if (row.Explicit || ExplicitTitle(row.Name)) excluded.Add(TitleKey(row.Name));
        var groups = listings.DistinctBy(row => (row.Offer.Store, row.Offer.Id))
            .GroupBy(row => TitleKey(row.Name))
            .Where(group => group.Key.Length != 0 && !excluded.Contains(group.Key));
        groups = topSellers
            ? groups.Where(group => group.Key.Contains(searchKey, StringComparison.Ordinal))
            : groups.OrderByDescending(group => group.Key == searchKey)
                .ThenByDescending(group => !request.Browse && group.Key.Contains(searchKey, StringComparison.Ordinal))
                .ThenByDescending(group => group.Count());
        var games = groups
            .SelectMany(group => group.DistinctBy(row => row.Offer.Store).Count() == group.Count()
                ? new[] { Combine(group) } : group.Select(row => Combine(new[] { row })))
            .Where(game => section switch
            {
                GameStoreSection.GamePass => game.GamePass,
                GameStoreSection.Deals => game.Offers.Any(offer => offer.OriginalPrice > offer.Price),
                _ => true
            })
            .ToArray();
        return new(games, failed.OrderBy(name => name).ToArray(), request.Country)
        {
            HasMore = catalogue?.LastPages.Values.Any(ids => ids.Length > 0) == true
        };
    }

    public static Task<GameStoreResults> CompareAsync(GameStoreGame game, CancellationToken cancellationToken, bool pricesOnly = false) =>
        CompareAsync(new Comparison(game, pricesOnly), cancellationToken);

    internal static async Task<GameStoreResults> CompareAsync(Comparison comparison, CancellationToken cancellationToken)
    {
        var game = comparison.Game;
        var results = await SearchAsync(StoreTitle(game.Name), cancellationToken, GameStoreSection.Highlights,
            null, comparison).ConfigureAwait(false);
        if (results.Games.FirstOrDefault() is { } match)
            game = Merge(game, match, results.UnavailableStores.Contains(Pass));
        if (!comparison.PricesOnly) game = await AddDescriptionAsync(game, cancellationToken).ConfigureAwait(false);
        return results with { Games = new[] { game } };
    }

    internal static GameStoreGame Merge(GameStoreGame game, GameStoreGame match, bool passUnavailable = false)
    {
        var offers = match.Offers.Select(offer =>
        {
            var previous = game.Offers.FirstOrDefault(old => old.Store == offer.Store);
            if (previous == null) return offer;
            var purchase = previous.Price.HasValue && previous.Currency == RegionInfo.CurrentRegion.ISOCurrencySymbol &&
                (offer.Price == null || offer.Currency != previous.Currency) ? previous : offer;
            return offer.Store == Microsoft && passUnavailable && previous.GamePass
                ? purchase with { GamePass = true } : purchase with { GamePass = offer.GamePass };
        }).Concat(game.Offers).DistinctBy(offer => offer.Store);
        return game with
        {
            Offers = Sort(offers),
            SteamId = First(match.SteamId, game.SteamId),
            Metacritic = match.Metacritic ?? (match.SteamId.Length > 0 && game.SteamId.Length > 0 &&
                match.SteamId != game.SteamId ? null : game.Metacritic),
            ImageUrl = First(game.ImageUrl, match.ImageUrl),
            Description = First(match.Description, game.Description),
            Publisher = First(match.Publisher, game.Publisher),
            ReleaseDate = First(match.ReleaseDate, game.ReleaseDate)
        };
    }

    public static async Task<GameStoreGame?> FindAsync(string name, string launcher, string id, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var request = new Request(SearchTitle(name), GameStoreSection.Highlights, cancellationToken) { Comparing = true };
        if (request.Browse) return null;
        try
        {
            var rows = launcher switch
            {
                "GOG Galaxy" or Gog => await GogAsync(request).ConfigureAwait(false),
                "Epic" or Epic => await EpicAsync(request).ConfigureAwait(false),
                "Xbox" or Pass or Microsoft => await MicrosoftAsync(request, null).ConfigureAwait(false),
                "Origin" or "EA app" or Ea => await EaAsync(request).ConfigureAwait(false),
                "Ubisoft Connect" or Ubisoft => await UbisoftAsync(request).ConfigureAwait(false),
                "Rockstar Games" or Rockstar => await RockstarAsync(request).ConfigureAwait(false),
                BattleNet => await BattleNetAsync(request).ConfigureAwait(false),
                _ => Array.Empty<Listing>()
            };
            var row = rows.FirstOrDefault(item => item.Offer.Id == id) ??
                rows.FirstOrDefault(item => TitleKey(item.Name) == TitleKey(name));
            if (row == null) return null;
            return await AddDescriptionAsync(Combine(new[] { row }), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error) when (Recoverable(error, cancellationToken)) { return null; }
    }

    private static GameStoreOffer[] Sort(IEnumerable<GameStoreOffer> offers) => offers
        .OrderByDescending(offer => offer.Currency == RegionInfo.CurrentRegion.ISOCurrencySymbol && offer.Price.HasValue)
        .ThenBy(offer => offer.Currency).ThenBy(offer => offer.Price ?? decimal.MaxValue)
        .ThenBy(offer => offer.Store, StringComparer.Ordinal).ToArray();

    private static GameStoreGame Combine(IEnumerable<Listing> rows)
    {
        var items = rows.ToArray();
        string Pick(Func<Listing, string> field) => items.Select(field).FirstOrDefault(value => value.Length > 0) ?? "";
        return new(items[0].Name, Pick(item => item.Image), Pick(item => item.Offer.Store == Steam ? item.Offer.Id : ""),
            Pick(item => item.Description), Pick(item => item.Publisher), Pick(item => item.ReleaseDate), Sort(items.Select(item => item.Offer)))
        {
            Metacritic = items.FirstOrDefault(item => item.Offer.Store == Steam)?.Metacritic
        };
    }

    internal static string SearchTitle(string title)
    {
        var name = title.Replace("™", "").Replace("®", "").Replace("©", "").Trim();
        foreach (var ending in new[] { " (PC)", " - PC", " (Windows)", " for Windows", " for Windows 10", " (Windows 10)", " - Windows Edition" })
            if (name.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
                return name[..^ending.Length].Trim();
        return name;
    }

    private static string StoreTitle(string title)
    {
        var name = SearchTitle(title);
        const string edition = " Standard Edition";
        if (name.EndsWith(edition, StringComparison.OrdinalIgnoreCase))
            name = name[..^edition.Length].TrimEnd(' ', '-', '–', ':');
        return name.Equals("Grand Theft Auto V Enhanced", StringComparison.OrdinalIgnoreCase) ? "Grand Theft Auto V" : name;
    }

    internal static string TitleKey(string title) => new(StoreTitle(title).Normalize(NormalizationForm.FormKC).ToUpperInvariant()
        .Where(character => char.IsLetterOrDigit(character) || character is '+' or '#').ToArray());

    private static bool Recoverable(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is HttpRequestException or System.IO.IOException or OperationCanceledException or JsonException or InvalidOperationException
            or FormatException or OverflowException or ArgumentException;

    private static async Task<JsonDocument> ReadAsync(string url, CancellationToken token, object? payload = null)
    {
        using var request = new HttpRequestMessage(payload == null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        if (payload != null) request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var response = await Client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
    }

    private static JsonElement At(JsonElement item, params string[] path)
    {
        foreach (var field in path)
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(field, out item))
                return default;
        return item;
    }

    private static IEnumerable<JsonElement> Items(JsonElement element) => element.ValueKind == JsonValueKind.Array
        ? element.EnumerateArray() : Array.Empty<JsonElement>();

    private static IEnumerable<JsonElement> RequiredItems(JsonElement element) => element.ValueKind == JsonValueKind.Array
        ? Items(element) : throw new JsonException();

    private static string Text(JsonElement item, params string[] path) => At(item, path).ToString().Trim();
    private static string First(params string[] strings) => strings.FirstOrDefault(value => value.Length > 0) ?? "";
    private static decimal? Amount(JsonElement item, string field) =>
        decimal.TryParse(Text(item, field), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            && value < 1000000000000m ? value : null;

    private static string DateLabel(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
        ? date.ToString("d MMM yyyy", CultureInfo.CurrentCulture) : "";

    private static string WebUrl(string value, params string[] domains)
    {
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) &&
            domains.Any(domain => uri.Host == domain || uri.Host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase)) ? uri.AbsoluteUri : "";
    }
}
