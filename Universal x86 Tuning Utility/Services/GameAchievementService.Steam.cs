using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Universal_x86_Tuning_Utility.Models;
using ValveKeyValue;

namespace Universal_x86_Tuning_Utility.Services;

public sealed partial class GameAchievementService
{
    private static string? SteamIcon(string app, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            if (uri.Host != "steamloopback.host") return value;
            var prefix = $"/clientassets/achievements/{app}/";
            if (!uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal)) return null;
            value = uri.AbsolutePath[prefix.Length..];
        }
        if (value.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)) value = value[..^4];
        return value.Length == 40 && value.All(Uri.IsHexDigit)
            ? $"https://shared.fastly.steamstatic.com/community_assets/images/apps/{app}/{value}.jpg" : null;
    }

    private static Dictionary<string, GameAchievement> ReadSteamStats(string root, uint user, string app, CancellationToken token,
        HashSet<string> hidden, out int total)
    {
        total = 0;
        KVObject? Load(string filename)
        {
            var path = Path.Combine(root, "appcache", "stats", filename);
            if (!File.Exists(path)) return null;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return stream.Length is > 0 and <= FileLimit ? KVSerializer.Create(KVSerializationFormat.KeyValues1Binary).Deserialize(stream) : null;
        }

        var language = GameMetadataService.SteamLanguage();
        string? Label(KVValue? value) => value?.ValueType == KVValueType.Collection
            ? value[language]?.ToString() ?? value["english"]?.ToString() : value?.ToString();

        var items = new Dictionary<string, GameAchievement>();
        try
        {
            var schema = Load($"UserGameStatsSchema_{app}.bin");
            var stats = schema?.Children.FirstOrDefault(s => s.Name == "stats");
            if (schema?.Name != app || stats == null) return items;
            KVObject? cache = null;
            try { cache = Load($"UserGameStats_{user}_{app}.bin"); }
            catch (Exception error) when (SteamFileError(error) || error is KeyValueException or InvalidOperationException) { }
            if (cache?.Name != "cache") cache = null;
            foreach (var stat in stats.Children)
            {
                token.ThrowIfCancellationRequested();
                var bits = stat.Children.FirstOrDefault(s => s.Name == "bits");
                if (bits == null) continue;
                total += bits.Children.Count();
                var group = cache?[stat.Name];
                long data = 0;
                var known = group?.ValueType == KVValueType.Collection &&
                    long.TryParse(group["data"]?.ToString(), out data) && data is >= int.MinValue and <= uint.MaxValue;
                foreach (var bit in bits.Children)
                {
                    var id = bit["name"]?.ToString();
                    var display = bit["display"];
                    if (id == null || display == null || !int.TryParse(bit.Name, out var index) || index is < 0 or > 31) continue;
                    var unlocked = known && (data & (1L << index)) != 0;
                    var url = SteamIcon(app, display[unlocked ? "icon" : "icon_gray"]?.ToString());
                    if (display["hidden"]?.ToString() == "1") hidden.Add(id);
                    var item = Achievement(Label(display["name"]) ?? id, Label(display["desc"]), url, unlocked, false);
                    items[id] = known ? item : item with { HasUnlockState = false };
                }
            }
        }
        catch (Exception ex) when (SteamFileError(ex) || ex is KeyValueException or InvalidOperationException
            or ArgumentException or InvalidCastException or NotSupportedException or KeyNotFoundException)
        {
            total = 0;
            items.Clear();
        }
        return items;
    }

    private static readonly HttpClient SteamCommunity = new(new HttpClientHandler { UseCookies = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = FileLimit };

    internal static async Task<GameAchievementSummary> SteamProfileAsync(GameAchievementSummary cached, CancellationToken token)
    {
        try
        {
            using var response = await SteamCommunity.GetAsync(cached.ProfileUrl + "?xml=1", token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return cached;
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var data = XDocument.Load(reader);
            return ReadSteamProfile(data, cached, token);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or XmlException or IOException)
        {
            return cached;
        }
    }

    private static GameAchievementSummary ReadSteamProfile(XDocument data, GameAchievementSummary cached, CancellationToken token)
    {
        if (data.Root?.Element("achievements") is not XElement achievements) return cached;
        var items = new List<GameAchievement>();
        foreach (var row in achievements.Elements("achievement"))
        {
            token.ThrowIfCancellationRequested();
            var done = (string?)row.Attribute("closed");
            if (done is not ("1" or "0") || (string?)row.Element("name") is not { Length: > 0 } name) return cached;
            items.Add(Achievement(name, (string?)row.Element("description"), (string?)row.Element(done == "1" ? "iconClosed" : "iconOpen"), done == "1",
                (string?)row.Attribute("hidden") == "1"));
        }
        var unlocked = items.Count(i => i.Unlocked);
        if (items.Count == 0 || items.Count < cached.Total || items.Count < cached.Items.Count ||
            unlocked < cached.Unlocked || unlocked < cached.Items.Count(i => i.Unlocked)) return cached;
        var sorted = items.OrderByDescending(i => i.Unlocked).ToArray();
        if (unlocked == items.Count && cached.Total != items.Count)
            return cached with { Items = sorted, Total = null, Unlocked = null };
        return cached with { Items = sorted, Unlocked = unlocked, Total = items.Count };
    }
}
