using Microsoft.Win32;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public sealed partial class GameAchievementService
{
    private const ulong SteamIdBase = 76561197960265728UL;
    private const int FileLimit = 8 * 1024 * 1024;

    public Task<GameAchievementSummary> LoadAsync(GameLibraryEntry game, CancellationToken token) => Task.Run(async () =>
    {
        try
        {
            return game.Launcher switch
            {
                "Steam" when uint.TryParse(game.Id, out var appId) => Steam(appId, token),
                "Microsoft Store" or "Xbox" or "Game Pass" => XboxGameCache.Load(game, token),
                "Epic Games" or "Epic" => await EpicAsync(game, token).ConfigureAwait(false),
                "GOG Galaxy" or "GOG" => Galaxy(game, token),
                _ => GameAchievementSummary.Empty
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or JsonException or FormatException or OverflowException or InvalidCastException or ArgumentException
            or InvalidOperationException or HttpRequestException or OperationCanceledException)
        {
            return GameAchievementSummary.Empty;
        }
    }, token);

    internal static GameAchievement Achievement(string name, string? description, string? icon, bool unlocked, bool hidden, double? progress = null)
    {
        if (hidden && !unlocked)
            return new(LocalizationService.Get("Hidden achievement"), null, null, false, null);
        if (!Uri.TryCreate(icon, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) ||
            !(uri.Host.EndsWith(".steamstatic.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".steamcommunity.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".xboxlive.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".epicgames.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".gog-statics.com", StringComparison.OrdinalIgnoreCase) ||
              uri.Host.EndsWith(".gog.com", StringComparison.OrdinalIgnoreCase)))
            icon = null;
        return new(name, description, icon, unlocked, unlocked ? 100 : progress is >= 0 and <= 100 ? progress : null);
    }

    internal static string? GetSteamPath()
    {
        try
        {
            using var steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (steam?.GetValue("SteamPath") is string path && Directory.Exists(path))
                return path;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        var fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        return Directory.Exists(fallback) ? fallback : null;
    }

    private static JToken? ReadJson(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length is 0 or > FileLimit) return null;
            using var text = new StreamReader(stream);
            using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None };
            return JToken.ReadFrom(reader);
        }
        catch (Exception ex) when (SteamFileError(ex) || ex is JsonException) { return null; }
    }

    private static IEnumerable<(string Section, string Key, string Value)> Values(string path, CancellationToken token)
    {
        if (!File.Exists(path)) yield break;
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > FileLimit * 2) yield break;
        using var reader = new StreamReader(stream);
        var section = "";
        while (reader.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            var parts = line.Split('"', 5);
            if (parts.Length == 3) section = parts[1];
            if (parts.Length == 5) yield return (section, parts[1], parts[3]);
        }
    }

    private static bool SteamFileError(Exception error) => error is IOException or UnauthorizedAccessException or System.Security.SecurityException;

    private static uint ActiveSteamUser()
    {
        try
        {
            using var active = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam\ActiveProcess");
            return active?.GetValue("ActiveUser") is int id ? unchecked((uint)id) : 0;
        }
        catch (Exception error) when (SteamFileError(error)) { return 0; }
    }

    private static (uint User, string? Name) SteamAccount(string root, uint active, CancellationToken token)
    {
        static uint UserId(string section) =>
            ulong.TryParse(section, NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
            id > SteamIdBase && id - SteamIdBase <= uint.MaxValue ? (uint)(id - SteamIdBase) : 0;

        try
        {
            var login = Values(Path.Combine(root, "config", "loginusers.vdf"), token)
                .GroupBy(row => UserId(row.Section))
                .Where(group => group.Key != 0)
                .Select(group => new
                {
                    Id = group.Key,
                    Name = group.FirstOrDefault(row => row.Key.Equals("PersonaName", StringComparison.OrdinalIgnoreCase)).Value,
                    Recent = group.Any(row => row.Key.Equals("MostRecent", StringComparison.OrdinalIgnoreCase) && row.Value == "1"),
                    Automatic = group.Any(row => row.Key.Equals("AutoLogin", StringComparison.OrdinalIgnoreCase) && row.Value == "1")
                }).ToArray();
            if (active != 0) return (active, login.FirstOrDefault(account => account.Id == active)?.Name);

            var candidates = login.Any(account => account.Recent) ? login.Where(account => account.Recent).ToArray()
                : login.Length > 1 ? login.Where(account => account.Automatic).ToArray() : login;
            if (candidates.Length == 1) return (candidates[0].Id, candidates[0].Name);
        }
        catch (Exception error) when (SteamFileError(error)) { }
        return (active, null);
    }

    private static GameAchievementSummary Steam(uint appId, CancellationToken token)
    {
        var root = GetSteamPath();
        if (root == null) return GameAchievementSummary.Empty;
        var (user, name) = SteamAccount(root, ActiveSteamUser(), token);
        if (user == 0) return GameAchievementSummary.Empty;
        var steamId = (SteamIdBase + user).ToString(CultureInfo.InvariantCulture);
        var config = Path.Combine(root, "userdata", user.ToString(CultureInfo.InvariantCulture), "config");
        var app = appId.ToString(CultureInfo.InvariantCulture);
        var summary = GameAchievementSummary.Empty with
        {
            Account = name ?? steamId,
            ProfileUrl = $"https://steamcommunity.com/profiles/{steamId}/stats/{app}/achievements/"
        };
        try
        {
            var minutes = Values(Path.Combine(config, "localconfig.vdf"), token)
                .FirstOrDefault(x => x.Section == app && x.Key.Equals("Playtime", StringComparison.OrdinalIgnoreCase)).Value;
            if (uint.TryParse(minutes, out var time)) summary = summary with { PlayTime = TimeSpan.FromMinutes(time) };
        }
        catch (Exception error) when (SteamFileError(error)) { }

        return ReadSteamProgress(Path.Combine(config, "librarycache"), root, user, steamId, app, summary, token);
    }

    private static GameAchievementSummary ReadSteamProgress(string cache, string root, uint user, string steamId,
        string app, GameAchievementSummary summary, CancellationToken token)
    {
        var data = ReadJson(Path.Combine(cache, app + ".json")) as JArray;
        JToken? Block(string key)
        {
            var pair = data?.OfType<JArray>().FirstOrDefault(p => p.Count == 2 && p[0].Type == JTokenType.String && (string?)p[0] == key);
            if (pair?[1] is not JObject block) return null;
            if (block["data"] is not JValue { Type: JTokenType.String } json) return block["data"];
            try { return JToken.Parse(json.ToString()); }
            catch (JsonException) { return null; }
        }

        var stats = Block("achievements") as JObject;
        var items = new Dictionary<string, GameAchievement>();
        var hidden = new HashSet<string>();
        void Add(JObject entry)
        {
            token.ThrowIfCancellationRequested();
            if (entry["strID"] is not JValue { Type: JTokenType.String, Value: string { Length: > 0 } key }) return;
            try
            {
                if (entry.Value<bool?>("bAchieved") is not { } done) return;
                items.TryGetValue(key, out var existing);
                if (!done && existing?.Unlocked == true) return;
                if (entry.Value<bool?>("bHidden") == true) hidden.Add(key);
                var min = entry.Value<double>("flMinProgress");
                var max = entry.Value<double>("flMaxProgress");
                var current = entry.Value<double?>("flCurrentProgress");
                var progress = max > min ? (current - min) * 100 / (max - min) : null;
                items[key] = Achievement(entry.Value<string>("strName") ?? existing?.Name ?? key,
                    entry.Value<string>("strDescription") ?? existing?.Description,
                    SteamIcon(app, entry.Value<string>("strImage")) ?? existing?.ImageUrl, done, false, progress ?? existing?.Percent);
            }
            catch (Exception error) when (error is InvalidCastException or FormatException or OverflowException) { }
        }

        if (stats != null)
            foreach (var group in stats.Properties().Select(p => p.Value).OfType<JArray>())
                foreach (var entry in group.OfType<JObject>()) Add(entry);
        if (Block("achievementmap") is JArray entries)
        {
            var account = user.ToString(CultureInfo.InvariantCulture);
            foreach (var pair in entries.OfType<JArray>())
                if (pair.Count == 2 && (pair[0].ToString() == steamId || pair[0].ToString() == account) && pair[1] is JContainer personal)
                    foreach (var entry in personal.DescendantsAndSelf().OfType<JObject>()) Add(entry);
        }

        token.ThrowIfCancellationRequested();
        var progress = ((ReadJson(Path.Combine(cache, "achievement_progress.json")) as JObject)?["mapCache"] as JArray)?
            .OfType<JArray>().LastOrDefault(row => row.Count == 2 && row[0].ToString() == app)?[1] as JObject;
        static int? Count(JToken? value) => value is JValue && int.TryParse(value.ToString(), out int count) && count >= 0 ? count : null;

        var local = ReadSteamStats(root, user, app, token, hidden, out int schemaTotal);
        foreach (var (key, achievement) in local)
        {
            if (!items.TryGetValue(key, out var prior) || achievement.Unlocked && !prior.Unlocked)
                items[key] = achievement;
            else if (prior.Unlocked == achievement.Unlocked)
                items[key] = prior with
                {
                    Name = prior.Name == key ? achievement.Name : prior.Name,
                    Description = prior.Description ?? achievement.Description,
                    ImageUrl = prior.ImageUrl ?? achievement.ImageUrl
                };
        }
        foreach (var key in hidden)
            if (items.TryGetValue(key, out var item) && !item.Unlocked)
                items[key] = Achievement(key, null, null, false, true) with { HasUnlockState = item.HasUnlockState };

        int total = Math.Max(schemaTotal, Math.Max(Count(progress?["total"]) ?? 0, Count(stats?["nTotal"]) ?? 0));
        if (items.Count > total) total = 0;
        int? unlocked = Count(progress?["unlocked"]);
        if (unlocked == null || unlocked > total) unlocked = Count(stats?["nAchieved"]);
        if (unlocked > total) unlocked = null;
        int earned = items.Values.Count(item => item.Unlocked);
        if (items.Count == total && items.Values.All(item => item.HasUnlockState)) unlocked = Math.Max(earned, unlocked ?? 0);
        else if (earned > unlocked) unlocked = null;
        return summary with
        {
            Items = items.Values.OrderByDescending(i => i.Unlocked).ToArray(),
            Total = total > 0 ? total : null,
            Unlocked = total > 0 ? unlocked : null
        };
    }
}
