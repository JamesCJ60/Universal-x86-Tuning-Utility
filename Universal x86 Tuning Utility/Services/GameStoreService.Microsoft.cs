using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private const string AllPcGames = "609d944c-d395-4c0a-9ea4-e9f39b52c1ad";
    private const string PopularPcGames = "a884932a-f02b-40c8-a903-a008c23b1df1";
    private const string DayOnePcGames = "4b59700c-801f-494a-a34c-842b8c98f154";

    private static async Task<Listing[]> MicrosoftAsync(Request request, List<string>? failed)
    {
        const int pageSize = 16;
        var catalogue = request.Catalogue;
        var membership = failed == null ? Task.FromResult(Array.Empty<string>()) :
            request.Comparison?.Grid is { } grid ? GridMembershipAsync(grid, request, failed) :
            catalogue?.PassIds is { } known ? Task.FromResult(known) : GamePassIdsAsync(request, failed, AllPcGames);
        var products = catalogue?.MicrosoftIds is { } previous ? Task.FromResult(previous) :
            request.ExistingOffer(Microsoft) is { Id: var existingId } && ProductId(existingId) ? Task.FromResult(new[] { existingId }) :
            !request.Browse ? MicrosoftSearchAsync(request) :
            request.Section == GameStoreSection.GamePass ? membership :
            request.Section == GameStoreSection.TopSellers ? MicrosoftTopPaidAsync(request) :
            GamePassIdsAsync(request, failed!, request.Section == GameStoreSection.NewReleases ? DayOnePcGames : PopularPcGames);
        await Task.WhenAll(membership, products).ConfigureAwait(false);
        var candidates = products.Result;
        if (catalogue != null)
        {
            if (catalogue.MicrosoftIds == null && request.Browse && request.Section is GameStoreSection.Highlights or GameStoreSection.Deals)
                candidates = candidates.Union(membership.Result, StringComparer.OrdinalIgnoreCase).ToArray();
            catalogue.PassIds = membership.Result;
            catalogue.MicrosoftIds = candidates;
        }
        var ids = candidates.Skip(request.Page * pageSize).Take(pageSize).ToArray();
        if (ids.Length == 0) return Array.Empty<Listing>();
        var included = membership.Result.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (request.PricesOnly && request.ExistingOffer(Microsoft) is { GamePass: true } pass) included.Add(pass.Id);
        var url = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={string.Join(",", ids)}&market={request.Country}" +
                  "&languages=en-US,neutral&fieldsTemplate=Details&platformdependencyname=windows.desktop";
        using var document = await ReadAsync(url, request.Token).ConfigureAwait(false);
        var games = new List<Listing>();
        foreach (var item in RequiredItems(At(document.RootElement, "Products")))
        {
            var id = Text(item, "ProductId");
            if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase) || Text(item, "ProductKind") is not ("Game" or "GameBundle" or "")) continue;
            if (request.Browse && request.Section == GameStoreSection.NewReleases &&
                (!DateTimeOffset.TryParse(Text(item, "Properties", "OriginalReleaseDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var release)
                    || release > DateTimeOffset.UtcNow || release < DateTimeOffset.UtcNow.AddMonths(-6))) continue;
            var local = Items(At(item, "LocalizedProperties")).FirstOrDefault();
            var images = Items(At(local, "Images"));
            var image = images.OrderByDescending(entry => Text(entry, "ImagePurpose") is "SuperHeroArt" or "FeaturePromotionalSquareArt" or "BoxArt")
                .Select(entry => WebUrl(Text(entry, "Uri"), "s-microsoft.com", "microsoft.com")).FirstOrDefault(value => value.Length > 0) ?? "";
            var availability = Items(At(item, "DisplaySkuAvailabilities"))
                .Where(sku => Text(sku, "Sku", "SkuType").ToLowerInvariant() is "full" or "bundle" or "" &&
                    At(sku, "Sku", "Properties", "IsTrial").ValueKind != JsonValueKind.True &&
                    At(sku, "Sku", "Properties", "IsSubscription").ValueKind != JsonValueKind.True &&
                    Text(sku, "Sku", "SubscriptionPolicyId").Length == 0)
                .SelectMany(sku => Items(At(sku, "Availabilities"))).ToArray();
            if (availability.Length > 0 && !availability.Any(SupportsDesktop)) continue;
            var prices = availability.Where(SupportsDesktop).Where(CanBuy)
                .Select(entry => At(entry, "OrderManagementData", "Price"))
                .Where(entry => Text(entry, "CurrencyCode") == request.Currency).ToArray();
            var purchase = prices.Where(price => Amount(price, "ListPrice") > 0)
                .OrderBy(price => Amount(price, "ListPrice")).FirstOrDefault();
            var current = Amount(purchase, "ListPrice");
            if (current == null && (!included.Contains(id) && prices.Any(price => Amount(price, "ListPrice") == 0 && Amount(price, "MSRP") == 0) ||
                At(item, "Properties", "IsFreeToPlay").ValueKind == JsonValueKind.True ||
                At(item, "Properties", "IsFree").ValueKind == JsonValueKind.True ||
                Regex.IsMatch(Text(local, "ProductDescription"), @"(?:^|[.!?\r\n])\s*Always free to play[.!?—-]", RegexOptions.NonBacktracking)))
                current = 0;
            var offer = new GameStoreOffer(Microsoft, id, $"https://apps.microsoft.com/detail/{id}?gl={request.Country}",
                current, Amount(purchase, "MSRP"), request.Currency, included.Contains(id));
            games.Add(new(Text(local, "ProductTitle"), offer, image, First(Text(local, "ShortDescription"), Text(local, "ProductDescription")),
                Text(local, "PublisherName"), DateLabel(Text(item, "Properties", "OriginalReleaseDate")), ExplicitProduct(item)));
        }
        if (failed != null && games.Any(game => game.Offer.Price == null))
            await CompleteMicrosoftPricesAsync(games, request).ConfigureAwait(false);
        return games.OrderBy(game => Array.FindIndex(ids, id => id.Equals(game.Offer.Id, StringComparison.OrdinalIgnoreCase))).ToArray();
    }

    private static async Task<string[]> MicrosoftTopPaidAsync(Request request)
    {
        var locale = Uri.EscapeDataString(CultureInfo.CurrentCulture.Name);
        var url = $"https://apps.microsoft.com/collections/computed/games/toppaid?hl={locale}&gl={request.Country}";
        var html = await ShopHtmlAsync(url, request.Token).ConfigureAwait(false);
        const string link = @"<a\b[^>]*?\shref\s*=\s*[""'](?:https://apps\.microsoft\.com)?/detail/([a-z0-9]{12})[/?#""']";
        return Regex.Matches(html, link, ShopOptions).Select(match => match.Groups[1].Value.ToUpperInvariant())
            .Distinct(StringComparer.Ordinal).ToArray();
    }

    private static async Task CompleteMicrosoftPricesAsync(List<Listing> games, Request request)
    {
        var missing = games.Where(game => game.Offer.Price == null).Select(game => game.Offer.Id).ToArray();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var url = $"https://catalog.gamepass.com/products?market={request.Country}&language=en-US&hydration=PCInline";
            using var document = await ReadAsync(url, budget.Token, new { Products = missing }).ConfigureAwait(false);
            foreach (var id in missing)
                ApplyAnonymousPrice(games, id, At(document.RootElement, "Products", id), request.Currency);
        }
        catch (Exception error) when (Recoverable(error, request.Token)) { }

        if (!games.Any(game => game.Offer.Price == null)) return;
        try
        {
            using var db = XboxGameCache.Open();
            foreach (var game in games.Where(game => game.Offer.Price == null).ToArray())
            {
                request.Token.ThrowIfCancellationRequested();
                var id = game.Offer.Id;
                var json = XboxGameCache.ReadValue(db, "product_summary", id);
                if (string.IsNullOrEmpty(json)) continue;
                using var summary = JsonDocument.Parse(json);
                var root = summary.RootElement;
                if (!long.TryParse(Text(root, "lastFetchedMS"), out var fetched) || !long.TryParse(Text(root, "cacheTimeInMS"), out var ttl)) continue;
                var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - fetched;
                if (age < 0 || age >= Math.Min(ttl, 86400000)) continue;
                var product = At(root, "data");
                if (Text(product, "StoreId") == id && Items(At(product, "availablePlatforms")).Any(platform => platform.ToString() == "PC"))
                    ApplyAnonymousPrice(games, id, product, request.Currency);
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
    }

    private static void ApplyAnonymousPrice(List<Listing> games, string id, JsonElement product, string currency)
    {
        var index = games.FindIndex(game => game.Offer.Id == id && game.Offer.Price == null);
        if (index < 0) return;
        var current = At(product, "prices", "anonymousPrice");
        var original = At(product, "prices", "msrp");
        if (current.ValueKind != JsonValueKind.Object)
        {
            current = At(product, "Prices", "AnonymousPrice");
            original = At(product, "Prices", "MSRP");
        }
        if (First(Text(current, "currencyCode"), Text(current, "CurrencyCode")) != currency) return;
        var price = Amount(current, "value") ?? Amount(current, "Value");
        if (price == null) return;
        var msrp = First(Text(original, "currencyCode"), Text(original, "CurrencyCode")) == currency
            ? Amount(original, "value") ?? Amount(original, "Value") : null;
        var game = games[index];
        games[index] = game with { Offer = game.Offer with { Price = price, OriginalPrice = msrp } };
    }

    private static async Task<string[]> MicrosoftSearchAsync(Request request)
    {
        try
        {
            var url = $"https://storeedgefd.dsx.mp.microsoft.com/v9.0/pages/searchResults?appVersion=22203.1401.0.0&market={request.Country}" +
                      $"&locale=en-US&deviceFamily=windows.desktop&mediaType=games&query={request.Query}";
            using var document = await ReadAsync(url, request.Token).ConfigureAwait(false);
            var result = RequiredItems(document.RootElement).Select(row => At(row, "Payload", "SearchResults"))
                .FirstOrDefault(list => list.ValueKind == JsonValueKind.Array);
            return ProductIds(RequiredItems(result));
        }
        catch (Exception error) when (Recoverable(error, request.Token))
        {
            var url = $"https://displaycatalog.mp.microsoft.com/v7.0/productFamilies/autosuggest?market={request.Country}&languages=en-US" +
                      $"&platformdependencyname=windows.desktop&productFamilyNames=Games&topProducts=12&query={request.Query}";
            using var document = await ReadAsync(url, request.Token).ConfigureAwait(false);
            return ProductIds(RequiredItems(At(document.RootElement, "Results")).SelectMany(family => Items(At(family, "Products"))));
        }
    }

    private static string[] ProductIds(IEnumerable<JsonElement> rows) => rows.Select(item => Text(item, "ProductId"))
        .Where(ProductId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static async Task<string[]> GridMembershipAsync(Catalogue grid, Request request, List<string> failed)
    {
        await grid.MembershipSlot.WaitAsync(request.Token).ConfigureAwait(false);
        try
        {
            return grid.PassIds ??= await GamePassIdsAsync(request, failed, AllPcGames).ConfigureAwait(false);
        }
        finally { grid.MembershipSlot.Release(); }
    }

    private static async Task<string[]> GamePassIdsAsync(Request request, List<string> failed, string catalogue)
    {
        try
        {
            var url = $"https://catalog.gamepass.com/sigls/v2?id={catalogue}&market={request.Country}&language=en-US";
            using var document = await ReadAsync(url, request.Token).ConfigureAwait(false);
            return RequiredItems(document.RootElement)
                .Select(item => item.ValueKind == JsonValueKind.String ? item.ToString() : Text(item, "id"))
                .Where(ProductId).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception error) when (Recoverable(error, request.Token))
        {
            lock (failed)
                if (!failed.Contains(Pass)) failed.Add(Pass);
            return Array.Empty<string>();
        }
    }

    private static bool ProductId(string value) => value.Length == 12 && value.All(char.IsAsciiLetterOrDigit);

    private static bool SupportsDesktop(JsonElement availability)
    {
        var platforms = Items(At(availability, "Conditions", "ClientConditions", "AllowedPlatforms"));
        return !platforms.Any() || platforms.Any(entry => Text(entry, "PlatformName").ToLowerInvariant() is "windows.desktop" or "windows.universal");
    }

    private static bool CanBuy(JsonElement availability)
    {
        if (!Items(At(availability, "Actions")).Any(action => action.ToString() == "Purchase")) return false;
        var conditions = At(availability, "Conditions");
        if (Restricted(conditions) || Restricted(At(conditions, "ClientConditions")) ||
            At(availability, "Properties", "IsSubscriptionOnly").ValueKind == JsonValueKind.True) return false;
        var now = DateTimeOffset.UtcNow;
        return (!DateTimeOffset.TryParse(Text(conditions, "StartDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) || start <= now)
            && (!DateTimeOffset.TryParse(Text(conditions, "EndDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) || end > now);
    }

    private static bool Restricted(JsonElement conditions)
    {
        foreach (var key in new[] { "RequiredEntitlements", "Ownership", "RequiredSubscriptions", "RequiredMemberships" })
        {
            var value = At(conditions, key);
            if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 ||
                value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Any() ||
                value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.String && value.GetString()?.Length > 0)
                return true;
        }
        return false;
    }
}
