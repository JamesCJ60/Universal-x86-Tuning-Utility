using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public sealed partial class GameAchievementService
{
    private static GameAchievementSummary Galaxy(GameLibraryEntry game, CancellationToken token)
    {
        if (!ulong.TryParse(game.Id, out var product)) return GameAchievementSummary.Empty;
        using var library = new ClientDatabase(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "GOG.com", "Galaxy", "storage", "galaxy-2.0.db"));
        var times = library.Query("SELECT minutesInGame FROM GameTimes WHERE releaseKey=? LIMIT 2", $"gog_{product}").ToArray();
        var summary = GameAchievementSummary.Empty;
        if (times.Length == 1 && uint.TryParse(times[0]["minutesInGame"], out var played))
            summary = summary with { PlayTime = TimeSpan.FromMinutes(played) };
        if (!Path.IsPathFullyQualified(game.Path)) return summary;
        var client = (string?)ReadJson(Path.Combine(game.Path, $"goggame-{product}.info"))?["clientId"];
        if (!ulong.TryParse(client, out var clientId)) return summary;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "GOG.com", "Galaxy", "Applications", clientId.ToString(), "Gameplay");
        if (!Directory.Exists(root)) return summary;
        var users = Directory.EnumerateDirectories(root).Select(Path.GetFileName)
            .Where(user => ulong.TryParse(user, out _)).Take(2).ToArray();
        if (users.Length != 1) return summary;
        summary = summary with { Account = users[0] };
        using var gameplay = new ClientDatabase(Path.Combine(root, users[0]!, "gameplay.db"));
        var items = new List<GameAchievement>();
        foreach (var row in gameplay.Query("SELECT * FROM Achievements LIMIT 10000"))
        {
            token.ThrowIfCancellationRequested();
            var name = row.GetValueOrDefault("name") ?? row.GetValueOrDefault("achievement_key");
            var when = row.GetValueOrDefault("unlock_time") ?? row.GetValueOrDefault("unlockTime");
            var unlocked = row.GetValueOrDefault("unlocked") ?? row.GetValueOrDefault("is_unlocked");
            if (string.IsNullOrWhiteSpace(name) || (unlocked == null && !row.ContainsKey("unlock_time") && !row.ContainsKey("unlockTime")))
                return summary;
            var done = unlocked != null ? unlocked == "1" : long.TryParse(when, out var date) && date > 0;
            items.Add(Achievement(name, row.GetValueOrDefault("description"),
                row.GetValueOrDefault(done ? "image_url_unlocked" : "image_url_locked"), done, row.GetValueOrDefault("hidden") == "1"));
        }
        return items.Count == 0 ? summary : summary with
        {
            Items = items.OrderByDescending(i => i.Unlocked).ToArray(), Unlocked = items.Count(i => i.Unlocked), Total = items.Count
        };
    }
}
