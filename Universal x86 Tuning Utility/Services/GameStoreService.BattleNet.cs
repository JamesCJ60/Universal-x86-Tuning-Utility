using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private static async Task<Listing[]> BattleNetPricesAsync(Request request, Listing[] rows)
    {
        if (!request.Comparing || request.Browse || rows.Length != 1) return rows;
        request.Token.ThrowIfCancellationRequested();
        var game = rows[0];
        var offer = game.Offer;
        var key = BattleNetKey(game.Name);
        if (offer.Store != BattleNet || offer.Price.HasValue || key != BattleNetKey(request.Term) ||
            WebUrl(offer.Url, "shop.battle.net").Length == 0 ||
            !Regex.IsMatch(offer.Id, @"^[a-z0-9_-]+$", ShopOptions) ||
            !new Uri(offer.Url).AbsolutePath.EndsWith("/product/" + offer.Id, StringComparison.Ordinal))
            return rows;

        var html = await ShopHtmlAsync(offer.Url, request.Token).ConfigureAwait(false);
        var product = BattleNetProduct(request, game, html);
        if (product.Offer.Price == null && offer.Url.StartsWith("https://eu.shop.battle.net/en-gb/product/", StringComparison.OrdinalIgnoreCase))
        {
            var alternative = "https://eu.shop.battle.net/en-us/product/" + offer.Id;
            html = await ShopHtmlAsync(alternative, request.Token).ConfigureAwait(false);
            var english = BattleNetProduct(request, product, html);
            if (english.Offer.Price != null)
                product = english with { Offer = english.Offer with { Url = alternative } };
        }
        return new[] { product };
    }

    private static Listing BattleNetProduct(Request request, Listing game, string html)
    {
        request.Token.ThrowIfCancellationRequested();
        if (html.Length == 0) return game;

        var offer = game.Offer;
        var key = BattleNetKey(game.Name);
        var body = Regex.Replace(html, @"<script\b.*?</script>|<style\b.*?</style>", "", ShopOptions);
        var heading = BattleNetKey(ShopText(ShopField(body, @"<h1\b[^>]*>(.*?)</h1>")));
        if (heading.Length > 0 && heading != key && heading != key + "STANDARDEDITION" &&
            !(key == "STARCRAFTREMASTERED" && heading == "STARCRAFT")) return game;

        var start = Math.Max(0, body.IndexOf("<h1", StringComparison.OrdinalIgnoreCase));
        var end = body.IndexOf("<h2", start, StringComparison.OrdinalIgnoreCase);
        if (end > 0) body = body[..end];
        var purchase = ShopText(Regex.Replace(body,
            @"<(?:s|del|strike)\b[^>]*>|<[a-z][^>]*\b(?:line-through|price-original|original-price|price-old|old-price|strikethrough)\b[^>]*>",
            " [old] ", ShopOptions));
        var artwork = ShopField(html, @"(<meta\b[^>]*property=[""']og:image[""'][^>]*>)");
        var image = ShopListing(request, BattleNet, game.Name, offer.Id, offer.Url, artwork, "").Image;
        game = game with { Image = First(game.Image, image) };

        if (offer.Id is "overwatch" or "starcraft-ii")
        {
            if (heading == key && Regex.IsMatch(purchase, @"\bPlay For Free\b|\bfree[- ]to[- ]play\b", ShopOptions) &&
                !Regex.IsMatch(purchase, @"\b(free trial|free weekend|limited time)\b", ShopOptions))
                game = game with { Offer = offer with { Price = 0m, Currency = request.Currency } };
            return game;
        }

        var candidates = new HashSet<decimal>();
        foreach (Match script in Regex.Matches(html, @"<script\b[^>]*type=[""']application/ld\+json[""'][^>]*>(.*?)</script>", ShopOptions))
        {
            request.Token.ThrowIfCancellationRequested();
            try
            {
                using var document = JsonDocument.Parse(script.Groups[1].Value);
                var root = document.RootElement;
                foreach (var product in Items(root).Concat(Items(At(root, "@graph"))).Append(root))
                {
                    if (Text(product, "@type") is not ("Product" or "VideoGame") ||
                        !BattleNetEdition(key, Text(product, "name"))) continue;
                    var offers = At(product, "offers");
                    foreach (var item in Items(offers).Append(offers))
                    {
                        var name = Text(item, "name");
                        if (Text(item, "@type") != "Offer" || Text(item, "priceCurrency") != request.Currency ||
                            Text(item, "validForMemberTier").Length > 0 || Text(item, "eligibleCustomerType").Length > 0 ||
                            Regex.IsMatch(Text(item, "priceSpecification"), "billingDuration|billingIncrement|validForMemberTier", ShopOptions) ||
                            name.Length == 0 && offers.ValueKind == JsonValueKind.Array && offers.GetArrayLength() > 1 ||
                            name.Length > 0 && !BattleNetEdition(key, name) && TitleKey(name) != "STANDARDEDITION" ||
                            Regex.IsMatch(Text(item, "availability"), "SoldOut|OutOfStock|Discontinued", ShopOptions))
                            continue;
                        if (Amount(item, "price") is decimal price && price > 0) candidates.Add(price);
                    }
                }
            }
            catch (JsonException) { }
        }

        var currency = $@"(?:{Regex.Escape(request.Currency)}|\u00a3|\u20ac|(?:US|CA?|AU?|R)?\$|z\u0142)";
        const string amount = @"\d+(?:[.,]\d{1,2})?";
        var prices = Regex.Matches(purchase, $@"{currency}\s*{amount}|\d+[.,]\d{{2}}\s*{currency}", ShopOptions);
        const string separator = @"(?:\s|[-:\u2013\u2014]|\[old\]|\d{1,3}%|was|now|save)*";
        decimal? original = null;
        decimal? Price(string value) => ShopListing(request, BattleNet, game.Name, offer.Id, offer.Url, "", value).Offer.Price;
        bool InvalidPrice(Match match)
        {
            var start = match.Index + match.Length;
            var after = purchase[start..Math.Min(purchase.Length, start + 48)];
            return after.Length > 0 && (char.IsDigit(after[0]) || after[0] is ',' or '.') ||
                Regex.IsMatch(after, @"^\s*(/|per\b|a month\b|monthly\b|subscription\b|with (game pass|membership)\b)", ShopOptions);
        }
        for (int i = 0; i < prices.Count; i++)
        {
            request.Token.ThrowIfCancellationRequested();
            var match = prices[i];
            var from = Math.Max(0, match.Index - 140);
            var before = purchase[from..match.Index];
            if (InvalidPrice(match)) continue;
            var prefix = Regex.Match(before, separator + "$", ShopOptions).Value;
            var title = before[..^prefix.Length];
            var label = BattleNetKey(title);
            if (!label.EndsWith(key, StringComparison.Ordinal) && !label.EndsWith(key + "STANDARDEDITION", StringComparison.Ordinal) &&
                !(heading == key && Regex.IsMatch(title,
                    $@"(?:^|(?:select a product|compare|vault edition(?:\s+{currency}\s*{amount})?|buy now)\s+)standard edition$", ShopOptions))) continue;
            if (Price(match.Value) is not decimal price || price <= 0) continue;
            if (i + 1 < prices.Count)
            {
                var next = prices[i + 1];
                var gap = purchase[(match.Index + match.Length)..next.Index];
                if (Regex.IsMatch(gap, "^" + separator + "$", ShopOptions))
                {
                    var markers = prefix + gap;
                    if (!markers.Contains("[old]") && !markers.Contains('%') &&
                        !markers.Contains("was", StringComparison.OrdinalIgnoreCase)) continue;
                    if (InvalidPrice(next) || Price(next.Value) is not decimal other || other <= 0) continue;
                    original = Math.Max(price, other);
                    candidates.Remove(original.Value);
                    candidates.Add(Math.Min(price, other));
                    i++;
                    continue;
                }
            }
            if (!prefix.Contains("[old]") && !prefix.Contains("was", StringComparison.OrdinalIgnoreCase))
                candidates.Add(price);
        }

        if (candidates.Count == 1)
            game = game with { Offer = offer with { Price = candidates.Single(), OriginalPrice = original, Currency = request.Currency } };
        return game;
    }

    private static string BattleNetKey(string name)
    {
        var key = TitleKey(name);
        if (key.EndsWith("BLACKOPS6FORPCBO6", StringComparison.Ordinal) || key.EndsWith("BLACKOPS7FORPCBO7", StringComparison.Ordinal))
            return key[..^8];
        return key.EndsWith("FORPC", StringComparison.Ordinal) ? key[..^5] : key;
    }

    private static bool BattleNetEdition(string key, string name)
    {
        var title = BattleNetKey(name);
        return title == key || title == key + "STANDARDEDITION";
    }
}
