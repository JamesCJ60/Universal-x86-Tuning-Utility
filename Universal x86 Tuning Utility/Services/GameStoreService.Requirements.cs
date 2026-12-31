using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private static string EditionKey(string title) =>
        new(SearchTitle(title).ToUpperInvariant().Where(c => char.IsLetterOrDigit(c) || c is '+' or '#').ToArray());

    private static readonly Lazy<Dictionary<string, (string Store, string Url)>> PublisherPages = new(() =>
    {
        var pages = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var game in RockstarProducts)
            pages.TryAdd(EditionKey(game.Name), (Rockstar, $"https://store.rockstargames.com/game/{game.Slug}"));
        if (pages.TryGetValue("GRANDTHEFTAUTOV", out var gta))
        {
            pages.TryAdd("GRANDTHEFTAUTOVENHANCED", gta);
            pages.TryAdd("GRANDTHEFTAUTOVLEGACY", gta);
        }
        foreach (var game in EaProducts)
            pages.TryAdd(EditionKey(game.Name), (Ea, $"https://www.ea.com/games/{game.Slug}?setLocale=en-us"));
        foreach (var game in UbisoftProducts)
            pages.TryAdd(EditionKey(game.Name), (Ubisoft, $"https://store.ubisoft.com/uk/{game.Slug}"));
        return pages;
    });

    internal static async Task<GameRequirements?> SupplementRequirementsAsync(string title, string launcher,
        IReadOnlyList<GameStoreOffer>? offers, GameRequirements? current, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (current?.IsComplete == true || !GameOfflineCache.NetworkAvailable) return current;
        var name = SearchTitle(title);
        var key = EditionKey(name);
        if (key.Length == 0 || name.Length > 256) return current;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        var epicFirst = launcher is Epic or "Epic" || launcher is not (Gog or "GOG Galaxy") &&
            offers?.Any(o => o.Store == Epic) == true && !offers.Any(o => o.Store == Gog);
        var microsoftFirst = launcher is Microsoft or Pass or "Xbox" or "Game Pass" ||
            offers?.Any(o => o.Store is Microsoft or Pass) == true;
        PublisherPages.Value.TryGetValue(key, out var page);
        var first = epicFirst ? Epic : Gog;
        var second = epicFirst ? Gog : Epic;
        var stores = microsoftFirst
            ? new[] { Microsoft, Rockstar, Ea, Ubisoft, BattleNet, first, second }
            : new[] { Rockstar, Ea, Ubisoft, BattleNet, first, second, Microsoft };
        foreach (var store in stores)
        {
            if (current?.IsComplete == true || budget.IsCancellationRequested) break;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            attempt.CancelAfter(TimeSpan.FromSeconds(2.5));
            try
            {
                GameRequirements? extra;
                if (store == Microsoft)
                    extra = await MicrosoftRequirementsAsync(name, key, offers, attempt.Token).ConfigureAwait(false);
                else if (store == BattleNet)
                    extra = await BattleNetRequirementsAsync(name, key, offers, attempt.Token).ConfigureAwait(false);
                else
                {
                    var offer = offers?.FirstOrDefault(o => o.Store == store);
                    var url = offer == null ? null : RequirementUrl(offer);
                    if (url == null && store == page.Store) url = page.Url;
                    if (url == null && (store == Rockstar ||
                        store == Ea && launcher is not (Ea or "EA app" or "Origin") ||
                        store == Ubisoft && launcher is not (Ubisoft or "Ubisoft Connect" or "Uplay") && !IsUbisoftSeries(key))) continue;
                    url ??= await FindRequirementsUrlAsync(store, name, key, attempt.Token).ConfigureAwait(false);
                    if (url == null) continue;
                    var html = await ShopHtmlAsync(url, attempt.Token).ConfigureAwait(false);
                    attempt.Token.ThrowIfCancellationRequested();
                    extra = StoreRequirements(store, key, html);
                }
                if (extra != null) current = current?.Supplement(extra) ?? extra;
            }
            catch (Exception error) when (Recoverable(error, token)) { }
        }
        token.ThrowIfCancellationRequested();
        return current;
    }

    private static async Task<string?> FindRequirementsUrlAsync(string store, string name, string key, CancellationToken token)
    {
        var request = new Request(name, GameStoreSection.Highlights, token) { Comparing = true };
        IEnumerable<Listing> listings;
        if (store == Ubisoft)
        {
            var site = new Uri("https://store.ubisoft.com/uk/");
            var results = await ShopHtmlAsync(site + $"search?q={request.Query}", token).ConfigureAwait(false);
            listings = UbisoftListings(request, site, results);
        }
        else if (store == Ea)
        {
            listings = await PublisherCatalogueAsync(request, Ea, "https://www.ea.com/games/library/pc-games",
                "https://www.ea.com/games/", EaProducts).ConfigureAwait(false);
        }
        else
        {
            listings = store == Gog ? await GogAsync(request).ConfigureAwait(false) : await EpicAsync(request).ConfigureAwait(false);
        }

        var match = listings.FirstOrDefault(row => EditionKey(row.Name) == key);
        return match == null ? null : RequirementUrl(match.Offer);
    }

    private static string? RequirementUrl(GameStoreOffer offer)
    {
        if (!Uri.TryCreate(offer.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length != 0) return null;
        var path = uri.AbsolutePath.TrimEnd('/');
        if (offer.Store == Ubisoft && uri.Host == "store.ubisoft.com" &&
            Regex.IsMatch(path, @"^/[a-z]{2,3}/[a-z0-9_-]+/[a-f0-9]{24}\.html$", ShopOptions) &&
            path.EndsWith("/" + offer.Id + ".html", StringComparison.OrdinalIgnoreCase))
            return "https://store.ubisoft.com/uk" + path[path.IndexOf('/', 1)..];
        if (offer.Store == Ea && uri.Host == "www.ea.com" && path == "/games/" + offer.Id &&
            Regex.IsMatch(path, @"^/games/[a-z0-9_-]+(?:/[a-z0-9_-]+)+$", ShopOptions))
            return $"https://www.ea.com{path}?setLocale=en-us";
        var slug = path[(path.LastIndexOf('/') + 1)..];
        if (slug.Length is 0 or > 200 || !Regex.IsMatch(slug, @"^[a-zA-Z0-9_-]+$")) return null;
        return offer.Store switch
        {
            Rockstar when uri.Host == "store.rockstargames.com" && path == "/game/" + slug && slug == offer.Id =>
                $"https://store.rockstargames.com/game/{slug}",
            Gog when uri.Host is "www.gog.com" or "gog.com" && path.Contains("/game/") => $"https://www.gog.com/en/game/{slug}",
            Epic when uri.Host == "store.epicgames.com" && path.Contains("/p/") => $"https://store.epicgames.com/p/{slug}?lang=en-US",
            _ => null
        };
    }

    private static GameRequirements? StoreRequirements(string store, string key, string html)
    {
        if (html.Length == 0 || html.Length > 6 * 1024 * 1024) return null;
        var body = Regex.Replace(html, @"<script\b[^>]*>.*?</script\s*>|<style\b[^>]*>.*?</style\s*>|<!--.*?-->", "", ShopOptions);
        if (store is Rockstar or Ea or Ubisoft) return PublisherRequirements(store, key, body);
        if (store == Gog)
        {
            const string prefix = "What are the system requirements for ";
            var question = body.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (question < 0) return null;
            var text = ShopText(body.Substring(question, Math.Min(16384, body.Length - question)));
            var end = text.IndexOf('?');
            if (end <= prefix.Length || EditionKey(text[prefix.Length..end]) != key) return null;
            var stop = text.IndexOf("Show more", end, StringComparison.OrdinalIgnoreCase);
            return GogRequirements(text[(end + 1)..(stop < 0 ? text.Length : stop)]);
        }

        foreach (Match heading in Regex.Matches(body, @"<h[1-4]\b[^>]*>(.*?)</h[1-4]>", ShopOptions))
        {
            const string suffix = " System Requirements";
            var title = ShopText(heading.Value);
            if (!title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || EditionKey(title[..^suffix.Length]) != key) continue;
            int start = heading.Index + heading.Length;
            return PublisherSpecs(body.Substring(start, Math.Min(65536, body.Length - start)), GameRequirementSource.Epic);
        }
        return null;
    }

    private static GameRequirements? GogRequirements(string text)
    {
        var tiers = Regex.Split(text, @"\b(?:Minimum|Recommended):\s*", ShopOptions);
        if (tiers.Length < 2 || !text.TrimStart().StartsWith("Minimum:", StringComparison.OrdinalIgnoreCase)) return null;
        GameSystemSpec Parse(string fields)
        {
            fields = fields.Trim();
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var parts = Regex.Split(fields, @"(?:^|,\s+)(System|OS|Processor(?: \(CPU\))?|CPU(?: speed)?|Memory(?: \(RAM\))?|RAM|System memory|" +
                @"Graphics(?: card| \(GPU\))?|GPU|Video card|Video graphics|VRAM|Storage|Hard drive|Sound|DirectX(?: version)?|Other):\s*",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            for (int i = 1; i + 1 < parts.Length; i += 2)
                values.TryAdd(parts[i], parts[i + 1]);
            return WindowsSpec(values, requireWindows: true);
        }

        var min = Parse(tiers[1]);
        var rec = Parse(tiers.Length > 2 ? tiers[2] : "");
        return StoreSpecs(min, rec, GameRequirementSource.Gog);
    }

    private static GameSystemSpec WindowsSpec(Dictionary<string, string> fields, bool requireWindows = false)
    {
        string? Read(params string[] labels)
        {
            foreach (var label in labels)
                if (fields.TryGetValue(label, out var raw) && raw.Length is > 0 and <= 480)
                {
                    var value = raw.Trim(' ', '"');
                    if (value is not ("" or "-" or "N/A" or "TBD")) return value;
                }
            return null;
        }

        var os = Read("System", "OS", "OS version");
        if (requireWindows && os?.Contains("Windows", StringComparison.OrdinalIgnoreCase) != true ||
            os != null && Regex.IsMatch(os, @"^(?:mac\s?os|os x|linux|ubuntu)", ShopOptions)) return new(null, null, null);
        var gpu = Read("Graphics", "Graphics card", "GPU", "Video card", "Graphics (GPU)", "Video graphics")
            ?? GameRequirements.DirectXRequirement(Read("DirectX", "DirectX version"));
        if (gpu != null && Read("VRAM") is { } vram && GameMemory.Gigabytes(vram) != null)
            gpu += ", VRAM: " + vram;
        if (gpu != null && Read("Other") is { } other &&
            (other.StartsWith("Integrated GPUs not supported", StringComparison.OrdinalIgnoreCase) ||
             other.StartsWith("Intel integrated graphics cards are not supported", StringComparison.OrdinalIgnoreCase)))
            gpu += " (" + other + ")";
        return new(Read("Processor", "CPU", "Processor (CPU)", "CPU speed"), gpu, Read("Memory", "RAM", "System memory", "Memory (RAM)"));
    }

    private static GameRequirements? StoreSpecs(GameSystemSpec minimum, GameSystemSpec recommended, GameRequirementSource source)
    {
        if (minimum.Cpu == null && minimum.Gpu == null && recommended.Cpu == null && recommended.Gpu == null &&
            GameMemory.Gigabytes(minimum.Ram) == null && GameMemory.Gigabytes(recommended.Ram) == null) return null;
        return new(minimum, recommended) { Sources = source };
    }
}
