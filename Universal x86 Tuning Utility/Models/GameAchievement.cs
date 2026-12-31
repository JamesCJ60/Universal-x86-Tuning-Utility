using System;
using System.Collections.Generic;
using System.Linq;

namespace Universal_x86_Tuning_Utility.Models;

public sealed record GameAchievement(string Name, string? Description, string? ImageUrl, bool Unlocked, double? Percent)
{
    public bool HasUnlockState { get; init; } = true;
}

public sealed record GameAchievementSummary(string? Account, TimeSpan? PlayTime, IReadOnlyList<GameAchievement> Items,
    int? Unlocked, int? Total, string? ProfileUrl)
{
    public double? Percent => Total > 0 ? 100d * Unlocked / Total : null;

    internal bool IsComplete => Total > 0 && Total == Items.Count && Unlocked.HasValue &&
        Items.All(item => item.HasUnlockState) && Unlocked == Items.Count(item => item.Unlocked);

    internal GameAchievementSummary WithSteamTotal(int? count)
    {
        if (count is not > 0 || count < Items.Count || count <= Total) return this;
        var known = count == Items.Count && Items.All(item => item.HasUnlockState);
        return this with { Total = count, Unlocked = known ? Items.Count(item => item.Unlocked) : Unlocked };
    }

    internal static GameAchievementSummary Empty { get; } = new(null, null, Array.Empty<GameAchievement>(), null, null, null);
}
