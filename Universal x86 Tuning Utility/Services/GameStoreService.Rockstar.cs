using System;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private static async Task<Listing[]> RockstarPricesAsync(Request request, Listing[] rows)
    {
        request.Token.ThrowIfCancellationRequested();
        if (!request.Comparing || request.Browse || rows.Length != 1) return rows;
        var row = rows[0];
        const string site = "https://store.rockstargames.com/";
        if (row.Offer.Store != Rockstar || row.Offer.GamePass || row.Offer.Price.HasValue ||
            !Regex.IsMatch(row.Offer.Id, @"^buy-[a-z0-9-]+$", ShopOptions) ||
            row.Offer.Url.TrimEnd('/') != site + "game/" + row.Offer.Id) return rows;

        var html = await ShopHtmlAsync(row.Offer.Url, request.Token).ConfigureAwait(false);
        request.Token.ThrowIfCancellationRequested();
        var product = RockstarProduct(request, row, html);
        if (product != null) return new[] { product };

        var english = site + "en/game/" + row.Offer.Id;
        html = await ShopHtmlAsync(english, request.Token).ConfigureAwait(false);
        request.Token.ThrowIfCancellationRequested();
        product = RockstarProduct(request, row, html);
        if (product != null) return new[] { product with { Offer = product.Offer with { Url = english } } };
        if (request.ExistingOffer(Rockstar) is { Price: not null } prior && prior.Currency == request.Currency)
            return rows;

        var catalogue = await ShopHtmlAsync(site + "view-all-games", request.Token).ConfigureAwait(false);
        var root = new Uri(site);
        foreach (Match anchor in Regex.Matches(catalogue, ShopAnchor, ShopOptions))
        {
            request.Token.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(root, WebUtility.HtmlDecode(anchor.Groups[1].Value), out var uri)) continue;
            var url = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            if (url != row.Offer.Url.TrimEnd('/') && url != english) continue;
            var body = ShopText(anchor.Value);
            var name = TitleKey(row.Name);
            if (!TitleKey(body).StartsWith(name, StringComparison.Ordinal)) continue;
            var price = RockstarPurchase(request, row, anchor.Value, body);
            if (price != null) return new[] { price with { Offer = price.Offer with { Url = url } } };
        }
        return rows;
    }

    private static Listing? RockstarProduct(Request request, Listing row, string html)
    {
        if (html.Length == 0) return null;
        html = Regex.Replace(html, @"<script\b[^>]*>.*?</script>|<style\b[^>]*>.*?</style>", "", ShopOptions);
        var headings = Regex.Matches(html, @"<h([1-3])\b[^>]*>(.*?)</h[1-3]>", ShopOptions);
        var heading = headings.FirstOrDefault(match => match.Groups[1].Value == "1");
        if (heading == null) return null;
        var title = TitleKey(Regex.Replace(ShopText(heading.Groups[2].Value), @"^Buy\s+", "", ShopOptions));
        var expected = TitleKey(row.Name);
        if (title != expected && !(row.Offer.Id == "buy-gta-v" &&
            title == "GRANDTHEFTAUTOVANDGRANDTHEFTAUTOONLINE" && expected is "GRANDTHEFTAUTOV" or "GRANDTHEFTAUTOVENHANCED") &&
            !(row.Offer.Id == "buy-grand-theft-auto-iv" && title == "GRANDTHEFTAUTOIVTHECOMPLETEEDITION" &&
              expected == "GRANDTHEFTAUTOIVCOMPLETEEDITION")) return null;

        var body = ShopText(html);
        if (!body.Contains("Rockstar Games Launcher", StringComparison.OrdinalIgnoreCase) &&
            !(body.Contains("System Requirements", StringComparison.OrdinalIgnoreCase) && body.Contains("Windows", StringComparison.OrdinalIgnoreCase)))
            return null;
        var image = ShopField(html, @"(<meta\b[^>]*property=[""']og:image[""'][^>]*>)");
        var comparing = false;
        for (var i = 0; i < headings.Count; i++)
        {
            request.Token.ThrowIfCancellationRequested();
            var current = headings[i];
            var level = current.Groups[1].Value;
            var key = TitleKey(ShopText(current.Groups[2].Value));
            if (level == "2") comparing = key == "COMPAREEDITIONS";
            if (current != heading && !(level == "3" && comparing && (key == expected || key == expected + "STANDARDEDITION"))) continue;
            var end = i + 1 < headings.Count ? headings[i + 1].Index : html.Length;
            var section = ShopText(html[(current.Index + current.Length)..end]);
            if (level == "1" && section.Contains("Compare Editions", StringComparison.OrdinalIgnoreCase)) continue;
            var start = section.IndexOf("Buy Now", StringComparison.OrdinalIgnoreCase);
            if (start < 0 || Regex.IsMatch(section[..start], @"\b(?:PlayStation|Xbox|PS[45]|Nintendo|DLC|upgrade)\b", ShopOptions)) continue;
            var purchase = Regex.Split(section[(start + 7)..], @"\b(?:Game Details|Key Features|Buy Now|System Requirements|Screenshots|FAQ)\b", ShopOptions)[0].Trim();
            if (purchase.Length is 0 or > 120) continue;
            var price = RockstarPurchase(request, row, image, purchase);
            if (price != null) return price;
        }
        return null;
    }

    private static Listing? RockstarPurchase(Request request, Listing row, string card, string text)
    {
        if (SubscriptionPrice(text) || Regex.IsMatch(text,
            @"\b(?:DLC|bundle|upgrade|add-on|online only|shark|gold bars|membership|per year|PlayStation|Xbox|PS[45]|Nintendo)\b|GTA\s*\+|/\s*(?:mo|month|year)\b", ShopOptions))
            return null;
        var price = ShopListing(request, Rockstar, row.Name, row.Offer.Id, row.Offer.Url, card, text);
        return price.Offer.Price > 0 && price.Offer.Currency == request.Currency
            ? row with { Offer = price.Offer, Image = First(row.Image, price.Image) } : null;
    }
}
