using System;
using System.Collections.Generic;
using System.Globalization;

namespace Universal_x86_Tuning_Utility.Models;

public enum MetascoreBand { Unfavourable, Mixed, Favourable }

public sealed record GameMetadata
{
    public string? SteamAppId { get; init; }
    public string? Description { get; init; }
    public string? HeroUrl { get; init; }
    public string? Publisher { get; init; }
    public string? ReleaseDate { get; init; }
    public int? Metacritic { get; init; }
    public int? SteamAchievementCount { get; init; }
    public GameRequirements? Requirements { get; init; }
    public MetascoreBand? ScoreBand => BandFor(Metacritic);
    internal static MetascoreBand? BandFor(int? score) => score switch
    {
        null or < 0 or > 100 => null,
        >= 75 => MetascoreBand.Favourable,
        >= 50 => MetascoreBand.Mixed,
        _ => MetascoreBand.Unfavourable
    };
    public IReadOnlyList<GameNewsItem> News { get; init; } = Array.Empty<GameNewsItem>();
}

public sealed record GameNewsItem(string Title, string Url, string? ImageUrl, string Source, DateTimeOffset Published)
{
    public string PublishedDate => Published.LocalDateTime.ToString("d MMM yyyy", CultureInfo.CurrentUICulture);
}
