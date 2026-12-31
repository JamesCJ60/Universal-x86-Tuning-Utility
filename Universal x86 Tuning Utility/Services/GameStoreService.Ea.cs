using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private static async Task<Listing[]> EaPricesAsync(Request request, Listing[] rows)
    {
        request.Token.ThrowIfCancellationRequested();
        if (request.Browse || rows.Length == 0) return rows;

        var key = TitleKey(request.Term);
        var matches = rows.Where(row => row.Offer.Store == Ea && TitleKey(row.Name) == key).Take(2).ToArray();
        if (matches.Length != 1) return rows;
        var row = matches[0];
        if (row.Offer.Price.HasValue && (request.PricesOnly || row.Image.Length > 0)) return rows;
        if (!Uri.TryCreate(row.Offer.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.Host != "www.ea.com" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.AbsolutePath.TrimEnd('/') != "/games/" + row.Offer.Id.Trim('/') || !row.Offer.Id.Contains('/')) return rows;

        var html = await ShopHtmlAsync(uri.GetLeftPart(UriPartial.Path), request.Token).ConfigureAwait(false);
        request.Token.ThrowIfCancellationRequested();
        if (html.Length == 0) return rows;
        var updated = EaProduct(request, row, html);
        request.Token.ThrowIfCancellationRequested();
        if (updated != row) rows[Array.IndexOf(rows, row)] = updated;
        return rows;
    }

    private static Listing EaProduct(Request request, Listing row, string html)
    {
        html = Regex.Replace(html, @"<script\b[^>]*>.*?</script>|<style\b[^>]*>.*?</style>", "", ShopOptions);
        var heading = Regex.Match(html, @"<h1\b[^>]*>(.*?)</h1>", ShopOptions);
        if (!heading.Success || TitleKey(ShopText(heading.Groups[1].Value)) != TitleKey(row.Name)) return row;

        var text = ShopText(html[(heading.Index + heading.Length)..]);
        var platform = text.IndexOf("Select Platform", StringComparison.OrdinalIgnoreCase);
        if (platform < 0) return row;
        var panel = text[..platform].TrimEnd();
        var label = panel.LastIndexOf("Base game", StringComparison.OrdinalIgnoreCase);
        if (label < 0 || panel.Length - label > 500) return row;
        panel = panel[label..];
        if (Regex.IsMatch(panel, @"\b(?:add[ -]?on|DLC|expansion|upgrade|trial|subscription|EA Play)\b", ShopOptions))
            return row;
        var action = Regex.Match(text.Substring(platform, Math.Min(400, text.Length - platform)),
            @"^Select Platform\s+(Buy|Download) on EA app for Windows\b", ShopOptions);
        if (!action.Success) return row;

        if (row.Image.Length == 0)
        {
            var image = ShopField(html, @"(<meta\b[^>]*\bproperty\s*=\s*[""']og:image[""'][^>]*>)");
            row = row with { Image = ShopListing(request, Ea, row.Name, row.Offer.Id, row.Offer.Url, image, "").Image };
        }
        var download = action.Groups[1].Value.Equals("Download", StringComparison.OrdinalIgnoreCase);
        var labelText = download ? "Available on" : "On EA app starting from";
        var start = panel.IndexOf(labelText, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return row;
        var prices = panel[(start + labelText.Length)..].Trim();
        var taxes = prices.IndexOf("Applicable taxes", StringComparison.OrdinalIgnoreCase);
        if (taxes >= 0) prices = prices[..taxes].TrimEnd();
        var parts = Regex.Split(prices, @"[-−]\s*\d{1,3}\s*%", ShopOptions);
        if (parts.Length > 2 || EaAmount(request, parts[0]) is not { } price || (price == 0) != download) return row;
        var original = parts.Length == 2 ? EaAmount(request, parts[1]) : null;
        if (parts.Length == 2 && (original == null || original <= price)) return row;
        return row with { Offer = row.Offer with { Price = price, OriginalPrice = original, Currency = request.Currency } };
    }

    private static decimal? EaAmount(Request request, string text)
    {
        var match = Regex.Match(text.Replace(" ", ""), @"^([^\d]*)(\d+(?:[.,]\d{1,2})?)([^\d]*)$", ShopOptions);
        if (!match.Success) return null;
        var mark = match.Groups[1].Value + match.Groups[3].Value;
        var currency = mark.ToUpperInvariant() switch
        {
            "£" => "GBP", "€" => "EUR", "US$" => "USD", "$" when request.Country == "US" => "USD",
            "CA$" or "C$" => "CAD", "A$" or "AU$" => "AUD", "NZ$" => "NZD", "MX$" => "MXN", "R$" => "BRL",
            "ZŁ" => "PLN", "¥" when request.Country == "JP" => "JPY", "₹" => "INR", "₩" => "KRW",
            "₺" => "TRY", "₴" => "UAH", "฿" => "THB", "₱" => "PHP", "RM" => "MYR", "RP" => "IDR",
            _ => mark.ToUpperInvariant()
        };
        return currency == request.Currency && decimal.TryParse(match.Groups[2].Value.Replace(',', '.'),
            NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
