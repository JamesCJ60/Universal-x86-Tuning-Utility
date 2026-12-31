using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private static async Task<Listing[]> SteamAsync(Request request)
    {
        if (!request.Comparing)
        {
            try { return await SteamResultsAsync(request).ConfigureAwait(false); }
            catch (Exception error) when (request.Page == 0 && (request.Browse || request.Section != GameStoreSection.TopSellers) &&
                Recoverable(error, request.Token))
            {
                if (request.Browse && request.Catalogue != null) request.Catalogue.SteamFeatured = true;
            }
        }
        var endpoint = request.Browse ? "featuredcategories?" : $"storesearch/?term={request.Query}&";
        using var document = await ReadAsync($"https://store.steampowered.com/api/{endpoint}cc={request.Country}&l={GameMetadataService.SteamLanguage()}", request.Token).ConfigureAwait(false);
        var category = request.Section switch
        {
            GameStoreSection.Deals => "specials",
            GameStoreSection.NewReleases => "new_releases",
            _ => "top_sellers"
        };
        var source = request.Browse ? At(document.RootElement, category) : document.RootElement;
        var rows = new List<Listing>();
        foreach (var item in RequiredItems(At(source, "items")).Take(20))
        {
            var id = Text(item, "id");
            var name = Text(item, "name");
            if (!uint.TryParse(id, out var appId) || !IsSteamGame(item, appId, name)) continue;
            var price = request.Browse ? item : At(item, "price");
            var current = Amount(price, request.Browse ? "final_price" : "final") / 100m;
            var original = Amount(price, request.Browse ? "original_price" : "initial") / 100m;
            var currency = Text(price, "currency");
            if (current == null && At(item, "is_free").ValueKind == JsonValueKind.True)
            {
                current = 0;
                currency = request.Currency;
            }
            var offer = new GameStoreOffer(Steam, id, $"https://store.steampowered.com/app/{id}/", current, original, currency);
            var image = First(Text(item, "header_image"), Text(item, "large_capsule_image"), Text(item, "tiny_image"));
            rows.Add(new(name, offer, First(WebUrl(image, "steamstatic.com"), $"https://cdn.akamai.steamstatic.com/steam/apps/{id}/header.jpg"),
                Explicit: ExplicitProduct(item, steam: true)) { Metacritic = GameMetadataService.MetacriticScore(item) });
        }
        return rows.ToArray();
    }

    private static async Task<Listing[]> SteamResultsAsync(Request request)
    {
        var count = request.Section == GameStoreSection.TopSellers ? 16 : 24;
        var start = (request.Catalogue?.SteamFeatured == true ? request.Page - 1 : request.Page) * count;
        var filter = request.Section switch
        {
            GameStoreSection.Deals => "specials=1",
            GameStoreSection.NewReleases => "filter=popularnew&sort_by=Released_DESC",
            GameStoreSection.TopSellers => "filter=topsellers",
            _ => "sort_by=_ASC"
        };
        var locale = $"cc={request.Country}&l={GameMetadataService.SteamLanguage()}";
        var url = $"https://store.steampowered.com/search/results/?term={request.Query}&start={start}&count={count}" +
                  $"&category1=998&os=win&infinite=1&untags=9130&{filter}&{locale}";
        using var document = await ReadAsync(url, request.Token).ConfigureAwait(false);
        var root = document.RootElement;
        if (start >= Amount(root, "total_count")) return Array.Empty<Listing>();
        if (At(root, "results_html").ValueKind != JsonValueKind.String) throw new JsonException();
        var rows = new List<Listing>();
        const RegexOptions options = RegexOptions.NonBacktracking | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline;
        const string rowPattern = @"<a\b[^>]*\bdata-ds-appid\s*=\s*[""'](\d+)[""'][^>]*>.*?</a>";
        foreach (Match match in Regex.Matches(Text(root, "results_html"), rowPattern, options))
        {
            request.Token.ThrowIfCancellationRequested();
            var row = match.Value;
            var id = match.Groups[1].Value;
            if (!uint.TryParse(id, out var appId) || row.Contains("data-ds-bundleid", StringComparison.OrdinalIgnoreCase) ||
                row.Contains("data-ds-packageid", StringComparison.OrdinalIgnoreCase)) continue;
            string Extract(string pattern) => WebUtility.HtmlDecode(Regex.Match(row, pattern, options).Groups[1].Value).Trim();
            var name = Extract(@"<span\b[^>]*\bclass=[""']title[""'][^>]*>([^<]*)</span>");
            if (!IsSteamGame(default, appId, name)) continue;
            var image = WebUrl(Extract(@"<img\b[^>]*\bsrc=[""']([^""']+)[""']"), "steamstatic.com");
            var price = Extract(@"\bdata-price-final=[""'](\d+)[""']");
            var current = long.TryParse(price, out var cents) ? cents / 100m : (decimal?)null;
            var label = Extract(@"\bclass=[""']discount_final_price[""'][^>]*>([^<]*)<");
            var currency = current == 0 || label.Contains(RegionInfo.CurrentRegion.CurrencySymbol, StringComparison.Ordinal)
                ? request.Currency : "";
            var originalLabel = Extract(@"\bclass=[""']discount_original_price[""'][^>]*>([^<]*)<");
            var original = decimal.TryParse(originalLabel, NumberStyles.Currency, CultureInfo.CurrentCulture, out var amount)
                ? amount : (decimal?)null;
            var offer = new GameStoreOffer(Steam, id, $"https://store.steampowered.com/app/{id}/", current, original, currency);
            var descriptors = Extract(@"\bdata-ds-descids\s*=\s*[""']([^""']*)[""']");
            var tags = Extract(@"\bdata-ds-tagids\s*=\s*[""']([^""']*)[""']");
            var adult = Regex.IsMatch(descriptors, @"\b[34]\b", options) || Regex.IsMatch(tags, @"\b9130\b", options);
            rows.Add(new(name, offer, First(image, $"https://cdn.akamai.steamstatic.com/steam/apps/{id}/header.jpg"), Explicit: adult));
            if (rows.Count == count) break;
        }
        if (rows.Count == 0 && start == 0 && Amount(root, "total_count") > 0) throw new JsonException();
        var missing = rows.Where(row => !row.Explicit && !ExplicitTitle(row.Name) && (row.Offer.Currency.Length == 0 ||
            request.Section == GameStoreSection.Deals && row.Offer.OriginalPrice == null)).ToArray();
        if (missing.Length == 0) return rows.ToArray();

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var ids = string.Join(",", missing.Select(row => row.Offer.Id));
            using var prices = await ReadAsync($"https://store.steampowered.com/api/appdetails?appids={ids}&filters=price_overview&{locale}", budget.Token).ConfigureAwait(false);
            foreach (var row in missing)
            {
                var price = At(prices.RootElement, row.Offer.Id, "data", "price_overview");
                if (Amount(price, "final") is not { } final || Text(price, "currency") is not { Length: 3 } currency) continue;
                var offer = row.Offer with { Price = final / 100m, OriginalPrice = Amount(price, "initial") / 100m, Currency = currency };
                rows[rows.IndexOf(row)] = row with { Offer = offer };
            }
        }
        catch (Exception error) when (Recoverable(error, request.Token)) { }
        return rows.ToArray();
    }

    private static bool IsSteamGame(JsonElement item, uint appId, string name)
    {
        if (appId is 0 or 250820 or 353370 or 353380 or 1059530 or 1059550 or 1615160 or 1615180 or 1675200 or 1696780
            or 4165870 or 4165890 or 4165910) return false;
        if (Text(item, "type") is not ("app" or "game" or "0" or "") ||
            At(item, "windows_available").ValueKind == JsonValueKind.False ||
            At(item, "platforms", "windows").ValueKind == JsonValueKind.False ||
            At(item, "streamingvideo").ValueKind == JsonValueKind.True ||
            At(item, "is_hardware").ValueKind == JsonValueKind.True ||
            At(item, "is_dlc").ValueKind == JsonValueKind.True ||
            At(item, "is_software").ValueKind == JsonValueKind.True) return false;
        if (TitleKey(name) is "" or "STEAMMACHINE" or "STEAMCONTROLLER" or "STEAMFRAME" or "STEAMLINK" or "STEAMDECK"
            or "STEAMDECKOLED" or "STEAMDECKLCD" or "STEAMDECKDOCKINGSTATION" or "VALVEINDEXVRKIT" or "VALVEINDEXBASESTATION"
            or "STEAMVR" or "WALLPAPERENGINE" or "OBSSTUDIO") return false;
        return !name.EndsWith(" Soundtrack", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(" - Digital Artbook", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(" - Season Pass", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<Listing[]> GogAsync(Request request)
    {
        var filter = request.Section switch
        {
            GameStoreSection.Deals => "discounted=eq:true&order=desc:trending",
            GameStoreSection.TopSellers => "order=desc:bestselling",
            GameStoreSection.NewReleases => "order=desc:releaseDate&releaseStatuses=in:released",
            _ => request.Browse ? "order=desc:trending" : ""
        };
        if (!request.Browse) filter = $"query=like:{request.Query}&{filter}";
        var url = $"https://catalog.gog.com/v1/catalog?limit=16&page={request.Page + 1}&countryCode={request.Country}&currencyCode={request.Currency}" +
                  $"&locale=en-GB&productType=in:game,pack&operatingSystems=in:windows&{filter}";
        JsonDocument response;
        try { response = await ReadAsync(url, request.Token).ConfigureAwait(false); }
        catch (HttpRequestException error) when (request.Page > 0 && error.StatusCode == HttpStatusCode.BadRequest) { return Array.Empty<Listing>(); }
        using var document = response;
        if (request.Page >= Amount(document.RootElement, "pages")) return Array.Empty<Listing>();
        var rows = new List<Listing>();
        foreach (var item in RequiredItems(At(document.RootElement, "products")).Take(16))
        {
            var id = Text(item, "id");
            var link = WebUrl(Text(item, "storeLink"), "gog.com");
            var systems = Items(At(item, "operatingSystems"));
            if (!ulong.TryParse(id, out _) || link.Length == 0 || Text(item, "productState") == "coming-soon" ||
                systems.Any() && !systems.Any(system => First(Text(system, "slug"), Text(system, "name"), system.ToString())
                    .Equals("windows", StringComparison.OrdinalIgnoreCase))) continue;
            var price = At(item, "price");
            var final = At(price, "finalMoney");
            var offer = new GameStoreOffer(Gog, id, link, Amount(final, "amount"), Amount(At(price, "baseMoney"), "amount"), Text(final, "currency"));
            var image = First(Text(item, "coverHorizontal"), Text(item, "galaxyBackgroundImage"), Text(item, "coverVertical"));
            var publisher = Items(At(item, "publishers")).Select(value => First(Text(value, "name"), value.ToString())).FirstOrDefault();
            rows.Add(new(Text(item, "title"), offer, WebUrl(image, "gog-statics.com"), Publisher: publisher ?? "",
                ReleaseDate: DateLabel(Text(item, "releaseDate")), Explicit: ExplicitProduct(item)));
        }
        return rows.ToArray();
    }

    internal static async Task<GameStoreGame> AddDescriptionAsync(GameStoreGame game, CancellationToken token)
    {
        var gog = game.Offers.FirstOrDefault(offer => offer.Store == Gog);
        if (gog == null || game.Description.Length > 0 || game.SteamId.Length > 0) return game;
        try
        {
            using var document = await ReadAsync($"https://api.gog.com/products/{gog.Id}?expand=description", token).ConfigureAwait(false);
            var description = At(document.RootElement, "description");
            var html = First(Text(description, "lead"), Text(description, "full"));
            var text = Regex.Replace(html, "<[^>]*>", " ", RegexOptions.NonBacktracking);
            return game with { Description = Regex.Replace(WebUtility.HtmlDecode(text), @"\s+", " ").Trim() };
        }
        catch (Exception error) when (Recoverable(error, token)) { return game; }
    }

    private const string EpicQuery = @"
        query Games($region: String!, $term: String, $sale: Boolean, $sort: String, $start: Int!) {
          Catalog {
            searchStore(country: $region, allowCountries: $region, locale: ""en-US"", keywords: $term,
              category: ""games/edition"", tag: ""9547"", comingSoon: false, start: $start, count: 16, onSale: $sale, sortBy: $sort, sortDir: ""DESC"") {
              elements {
                id title description productSlug pcReleaseDate releaseDate publisherDisplayName seller { name }
                tags { id } keyImages { type url }
                catalogNs { mappings(pageType: ""productHome"") { pageSlug } } offerMappings { pageSlug }
                price(country: $region) { totalPrice { currencyCode currencyInfo { decimals } originalPrice discountPrice } }
              }
            }
          }
        }";

    private static async Task<Listing[]> EpicAsync(Request request)
    {
        var variables = new
        {
            region = request.Country,
            start = request.Page * 16,
            term = request.Browse ? null : request.Term,
            sale = request.Section == GameStoreSection.Deals ? true : (bool?)null,
            sort = request.Browse ? request.Section == GameStoreSection.NewReleases ? "releaseDate" : "viewableDate" : null
        };
        var payload = new { query = EpicQuery, variables };
        try
        {
            using var document = await ReadAsync("https://store.epicgames.com/graphql", request.Token, payload).ConfigureAwait(false);
            return EpicListings(document.RootElement);
        }
        catch (Exception error) when (Recoverable(error, request.Token))
        {
            using var document = request.Page == 0 && request.Browse && request.Section != GameStoreSection.NewReleases
                ? await ReadAsync($"https://store-site-backend-static.ak.epicgames.com/freeGamesPromotions?locale=en-US&country={request.Country}&allowCountries={request.Country}", request.Token).ConfigureAwait(false)
                : await ReadAsync("https://graphql.epicgames.com/graphql", request.Token, payload).ConfigureAwait(false);
            return EpicListings(document.RootElement);
        }
    }

    private static Listing[] EpicListings(JsonElement root)
    {
        var rows = new List<Listing>();
        foreach (var item in RequiredItems(At(root, "data", "Catalog", "searchStore", "elements")).Take(16))
        {
            var slug = First(Text(Items(At(item, "offerMappings")).FirstOrDefault(), "pageSlug"),
                Text(Items(At(item, "catalogNs", "mappings")).FirstOrDefault(), "pageSlug"),
                Text(item, "productSlug").Replace("/home", ""));
            var tags = Items(At(item, "tags")).ToArray();
            if (slug.Length == 0 || Text(item, "id").Length == 0 || tags.Length > 0 && !tags.Any(tag => Text(tag, "id") == "9547")) continue;
            var date = First(Text(item, "pcReleaseDate"), Text(item, "releaseDate"), Text(item, "effectiveDate"));
            if (DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var release) && release > DateTimeOffset.UtcNow) continue;
            var price = At(item, "price", "totalPrice");
            var places = (int)Math.Clamp(Amount(At(price, "currencyInfo"), "decimals") ?? 2, 0m, 4m);
            var divisor = (decimal)Math.Pow(10, places);
            var link = "https://store.epicgames.com/p/" + Uri.EscapeDataString(slug);
            var offer = new GameStoreOffer(Epic, Text(item, "id"), link, Amount(price, "discountPrice") / divisor,
                Amount(price, "originalPrice") / divisor, Text(price, "currencyCode"));
            var image = Items(At(item, "keyImages")).OrderByDescending(image => Text(image, "type") == "OfferImageWide").FirstOrDefault();
            var imageUrl = Text(image, "url");
            rows.Add(new(Text(item, "title"), offer, WebUrl(imageUrl, "epicgames.com", "unrealengine.com"),
                Text(item, "description"), First(Text(item, "publisherDisplayName"), Text(item, "seller", "name")), DateLabel(date), ExplicitProduct(item)));
        }
        return rows.ToArray();
    }
}
