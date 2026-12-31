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
    private static async Task<GameRequirements?> BattleNetRequirementsAsync(string name, string key,
        IReadOnlyList<GameStoreOffer>? offers, CancellationToken token)
    {
        if (key.EndsWith("STANDARDEDITION", StringComparison.Ordinal) || key.Contains("FORPC", StringComparison.Ordinal))
            key = BattleNetKey(name);
        if (!BattleNetSlugs.Value.TryGetValue(key == "OVERWATCH2" ? "OVERWATCH" : key, out var slug))
        {
            var offer = offers?.FirstOrDefault(row => row.Store == BattleNet);
            if (offer == null || !Regex.IsMatch(offer.Id, @"^[a-z0-9_-]{1,150}$", ShopOptions) ||
                !Uri.TryCreate(offer.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Host is not ("us.shop.battle.net" or "eu.shop.battle.net") ||
                !uri.AbsolutePath.TrimEnd('/').EndsWith("/product/" + offer.Id, StringComparison.Ordinal)) return null;
            slug = offer.Id;
        }

        var html = await ShopHtmlAsync($"https://us.shop.battle.net/en-us/product/{slug}", token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return BattleNetRequirements(key, html);
    }

    private static GameRequirements? BattleNetRequirements(string key, string html)
    {
        if (key.Length == 0 || html.Length == 0 || html.Length > 6 * 1024 * 1024) return null;
        var body = Regex.Replace(html, @"<script\b[^>]*>.*?</script\s*>|<style\b[^>]*>.*?</style\s*>|<!--.*?-->", "", ShopOptions);
        var title = BattleNetKey(ShopText(ShopField(body, @"<h1\b[^>]*>(.*?)</h1>")));
        if (title != key && !(key == "STARCRAFTREMASTERED" && title == "STARCRAFT") &&
            !(key == "OVERWATCH2" && title == "OVERWATCH")) return null;

        foreach (Match heading in Regex.Matches(body, @"<h2\b[^>]*>.*?</h2>", ShopOptions))
        {
            if (!ShopText(heading.Value).Equals("System Requirements", StringComparison.OrdinalIgnoreCase)) continue;
            var start = heading.Index + heading.Length;
            var section = body.Substring(start, Math.Min(65536, body.Length - start));
            var end = section.IndexOf("<h2", StringComparison.OrdinalIgnoreCase);
            if (end >= 0) section = section[..end];
            section = Regex.Replace(section, @"\b(Minimum|Recommended)\s+(?:Requirements|Specifications)\b", "$1", ShopOptions);
            var platforms = Regex.Matches(section, @"<h3\b[^>]*>\s*Minimum\s*</h3>", ShopOptions);
            if (platforms.Count == 0) return PublisherSpecs(section, GameRequirementSource.BattleNet);
            for (var index = 0; index < platforms.Count; index++)
            {
                var stop = index + 1 < platforms.Count ? platforms[index + 1].Index : section.Length;
                var specs = PublisherSpecs(section[platforms[index].Index..stop], GameRequirementSource.BattleNet);
                if (specs != null) return specs;
            }
        }
        return null;
    }
}
