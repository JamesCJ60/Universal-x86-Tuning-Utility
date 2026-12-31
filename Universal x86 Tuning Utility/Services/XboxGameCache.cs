using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

internal static class XboxGameCache
{
    internal static ClientDatabase Open() => new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Packages", "Microsoft.GamingApp_8wekyb3d8bbwe", "LocalState", "AsyncCache.db"));

    internal static string? ReadValue(ClientDatabase db, string scope, string key) =>
        db.Query("SELECT value FROM AsyncCache WHERE scope=? AND key=? ORDER BY scopeVersion DESC LIMIT 1", scope, key)
            .FirstOrDefault()?.GetValueOrDefault("value");

    private static JToken? Read(ClientDatabase db, string scope, string key)
    {
        var data = ReadValue(db, scope, key);
        return string.IsNullOrWhiteSpace(data) ? null : JToken.Parse(data);
    }

    private static JObject? Product(ClientDatabase db, string package)
    {
        var parts = package.Split('_');
        var family = parts.Length == 5 ? parts[0] + "_" + parts[4] : package;
        var product = (string?)Read(db, "product_altid_pfn", family)?["data"];
        return product == null ? null : Read(db, "product_summary", product)?["data"] as JObject;
    }

    private static JObject? ReadProduct(string package)
    {
        try
        {
            using var db = Open();
            return Product(db, package);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            return null;
        }
    }

    internal static GameMetadata? GetDetails(string package)
    {
        if (ReadProduct(package) is not { } product) return null;
        return new GameMetadata
        {
            Description = product["shortDescription"]?.ToString(),
            Publisher = (product["publisher"] as JValue ?? product["developer"] as JValue)?.ToString(),
            HeroUrl = Artwork(product, "TITLEDHEROART") ?? Artwork(product, "BOXART")
        };
    }

    private static string? Artwork(JObject? product, string purpose)
    {
        var art = product?["artwork"]?.OfType<JObject>().FirstOrDefault(a => (string?)a["purpose"] == purpose);
        return art?.Value<string>("uri") is string url && url.StartsWith("https://store-images.s-microsoft.com/", StringComparison.OrdinalIgnoreCase)
            ? url : null;
    }

    internal static GameAchievementSummary Load(GameLibraryEntry game, CancellationToken token)
    {
        using var db = Open();
        var users = db.Query("SELECT DISTINCT key FROM AsyncCache WHERE scope='user_profile' LIMIT 2").ToArray();
        if (users.Length != 1 || !ulong.TryParse(users[0]["key"], out var id)) return GameAchievementSummary.Empty;
        var gamertag = Read(db, "user_profile", id.ToString())?["gamertag"];
        var account = gamertag is JObject tag ? tag.Value<string>("uniqueGamertag") ?? tag.Value<string>("legacyGamertag") : (string?)gamertag;
        var summary = GameAchievementSummary.Empty with
        {
            Account = account,
            ProfileUrl = account == null ? null : $"https://www.xbox.com/play/user/{Uri.EscapeDataString(account)}"
        };
        var title = Product(db, game.Id)?["alternateIds"]?.OfType<JObject>()
            .FirstOrDefault(a => (string?)a["idType"] == "XBOXTITLEID")?.Value<string>("id");
        if (title == null)
        {
            var titles = db.Query("SELECT value FROM AsyncCache WHERE scope='achievements' AND key GLOB ? LIMIT 2000", $"titleInfo_{id}_*")
                .Select(row => { token.ThrowIfCancellationRequested(); return row["value"]; })
                .Where(s => !string.IsNullOrEmpty(s)).Select(s => JObject.Parse(s!))
                .Where(t => string.Equals(t.Value<string>("name"), game.Name, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Value<string>("titleId")).Distinct().Take(2).ToArray();
            if (titles.Length != 1) return summary;
            title = titles[0];
        }
        token.ThrowIfCancellationRequested();
        if (!uint.TryParse(title, out _)) return summary;
        var stats = Read(db, "achievements", $"userStats_{id}_{title}") as JArray;
        var minutes = stats?.OfType<JObject>().FirstOrDefault(s => (string?)s["name"] == "MinutesPlayed")?.Value<string>("value");
        if (uint.TryParse(minutes, out var played)) summary = summary with { PlayTime = TimeSpan.FromMinutes(played) };
        if (Read(db, "achievements", $"achievements_{id}_{title}") is not JArray data) return summary;
        var items = new List<GameAchievement>();
        foreach (var item in data.OfType<JObject>())
        {
            token.ThrowIfCancellationRequested();
            if (item.Value<bool?>("isUnlocked") is not { } done || item.Value<string>("name") is not { } name) continue;
            done &= !item.Value<bool>("isRevoked");
            items.Add(GameAchievementService.Achievement(name, (string?)item["description"]?[done ? "unlocked" : "locked"],
                item.Value<string>("imageUrl"), done, item.Value<bool>("isSecret"), item.Value<double?>("percentComplete")));
        }
        return summary with { Items = items.OrderByDescending(i => i.Percent).ToArray(), Unlocked = items.Count(i => i.Unlocked), Total = items.Count };
    }
}
