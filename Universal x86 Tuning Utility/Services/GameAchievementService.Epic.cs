using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public sealed partial class GameAchievementService
{
    private const string EpicProfile = @"
        query Progress($account: String!, $sandbox: String!, $locale: String!) {
          PlayerProfile { playerProfile(epicAccountId: $account) {
            displayName
            achievementsSummaries { ... on PlayerAchievementResponseSuccess {
              data { sandboxId totalUnlocked productAchievements(locale: $locale) { totalAchievements } }
            } }
          } }
          Achievement { productAchievementsRecordBySandbox(sandboxId: $sandbox, locale: $locale) {
            productId totalAchievements
            achievements { achievement {
              name hidden unlockedDisplayName lockedDisplayName unlockedDescription lockedDescription unlockedIconLink lockedIconLink
            } }
          } }
        }";

    private const string EpicProgress = @"
        query Progress($account: String!, $product: String!) {
          PlayerProfile { playerProfile(epicAccountId: $account) {
            productAchievements(productId: $product) { ... on PlayerProductAchievementsResponseSuccess {
              data { sandboxId totalUnlocked playerAchievements { playerAchievement { achievementName unlocked progress } } }
            } }
          } }
        }";

    private static async Task<GameAchievementSummary> EpicAsync(GameLibraryEntry game, CancellationToken token)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var cache = Path.Combine(local, "com.epicgames.eglv2", "cache", "prod", "account");
        var saves = Path.Combine(local, "EpicGamesLauncher", "Saved", "Saves");
        var root = Directory.Exists(cache) ? cache : saves;
        if (!Directory.Exists(root)) return GameAchievementSummary.Empty;
        var accounts = Directory.EnumerateDirectories(root).Select(Path.GetFileName)
            .Where(name => Guid.TryParseExact(name, "N", out _)).Take(2).ToArray();
        if (accounts.Length != 1) return GameAchievementSummary.Empty;
        var account = accounts[0]!;
        var summary = GameAchievementSummary.Empty with { ProfileUrl = $"https://store.epicgames.com/u/{account}" };
        var manifest = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat");
        var installation = ReadJson(manifest)?["InstallationList"]?.OfType<JObject>().FirstOrDefault(item =>
            (string?)item["AppName"] == game.Id || (string?)item["ArtifactId"] == game.Id ||
            (!string.IsNullOrEmpty(game.Path) && string.Equals((string?)item["InstallLocation"], game.Path, StringComparison.OrdinalIgnoreCase)));
        if (installation?.Value<string>("NamespaceId") is not { Length: > 0 } sandbox) return summary;
        var playTime = ReadJson(Path.Combine(cache, account, "playtime-cache.json")) as JContainer;
        var seconds = playTime?.Descendants().OfType<JObject>().FirstOrDefault(item => item.Value<string>("artifactId") is string artifact &&
            artifact == installation.Value<string>("ArtifactId"))?.Value<long?>("totalTime");
        if (seconds is >= 0 and <= uint.MaxValue) summary = summary with { PlayTime = TimeSpan.FromSeconds(seconds.Value) };

        if (!GameOfflineCache.NetworkAvailable) return summary;
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
            { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = FileLimit };
        async Task<JToken?> Query(string query, object variables)
        {
            using var response = await http.PostAsJsonAsync("https://graphql.epicgames.com/graphql", new { query, variables }, token).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? JObject.Parse(await response.Content.ReadAsStringAsync(token).ConfigureAwait(false))["data"] : null;
        }
        try
        {
            var data = await Query(EpicProfile, new { account, sandbox, locale = LocalizationService.CurrentCultureName }).ConfigureAwait(false);
            if (data?["PlayerProfile"]?["playerProfile"] is not JObject player) return summary;
            summary = summary with { Account = player.Value<string>("displayName") };
            var totals = player.SelectToken("achievementsSummaries.data")?.OfType<JObject>().FirstOrDefault(item => (string?)item["sandboxId"] == sandbox);
            var definitions = data.SelectToken("Achievement.productAchievementsRecordBySandbox") as JObject;
            var total = totals?.SelectToken("productAchievements.totalAchievements")?.Value<int?>() ?? definitions?.Value<int?>("totalAchievements");
            var unlocked = totals?.Value<int?>("totalUnlocked");
            if (total is > 0 && unlocked is >= 0 && unlocked <= total)
                summary = summary with { Total = total, Unlocked = unlocked };
            if (definitions?.Value<string>("productId") is not { Length: > 0 } product || definitions["achievements"] is not JArray achievements)
                return summary;
            var detail = await Query(EpicProgress, new { account, product }).ConfigureAwait(false);
            if (detail?.SelectToken("PlayerProfile.playerProfile.productAchievements.data") is not JObject progress ||
                progress.Value<string>("sandboxId") != sandbox || progress["playerAchievements"] is not JArray entries ||
                progress.Value<int?>("totalUnlocked") is not int count || count < 0 || count > achievements.Count)
                return summary;
            var states = new Dictionary<string, JObject>();
            foreach (var record in entries.OfType<JObject>())
                if (record["playerAchievement"] is JObject state && state.Value<string>("achievementName") is { } key)
                    states[key] = state;
            var items = new List<GameAchievement>();
            foreach (var record in achievements.OfType<JObject>())
            {
                token.ThrowIfCancellationRequested();
                if (record["achievement"] is not JObject item || item.Value<string>("name") is not { } key) continue;
                var state = states.GetValueOrDefault(key);
                var done = state?.Value<bool?>("unlocked") == true;
                var prefix = done ? "unlocked" : "locked";
                items.Add(Achievement(item.Value<string>(prefix + "DisplayName") ?? key, item.Value<string>(prefix + "Description"),
                    item.Value<string>(prefix + "IconLink"), done, item.Value<bool>("hidden"), state?.Value<double?>("progress") * 100));
            }
            if (items.Count(i => i.Unlocked) == count && items.Count > 0)
                return summary with { Items = items.OrderByDescending(i => i.Percent).ToArray(), Total = total ?? items.Count, Unlocked = count };
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException) { }
        return summary;
    }
}
