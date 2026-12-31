using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Universal_x86_Tuning_Utility.Services;

namespace Universal_x86_Tuning_Utility.Models;

public enum GameStoreSection { Highlights, Deals, GamePass, NewReleases, TopSellers }

public sealed record GameStoreResults(IReadOnlyList<GameStoreGame> Games, IReadOnlyList<string> UnavailableStores, string Country)
{
    public bool HasMore { get; init; }
}

public sealed record GameStoreGame(string Name, string ImageUrl, string SteamId, string Description,
    string Publisher, string ReleaseDate, IReadOnlyList<GameStoreOffer> Offers)
{
    public int? Metacritic { get; init; }
    public GameStoreOffer? Best => Offers.Where(offer => offer.Price.HasValue && offer.Currency == RegionInfo.CurrentRegion.ISOCurrencySymbol)
        .MinBy(offer => offer.Price);
    public bool GamePass => Offers.Any(offer => offer.GamePass);
    public string PriceText => Best?.PriceText ?? "";
}

public sealed record GameStoreOffer(string Store, string Id, string Url, decimal? Price, decimal? OriginalPrice, string Currency, bool GamePass = false)
{
    public string PriceText => Price == 0 ? LocalizationService.Get("Free") : Money(Price);
    public string OriginalPriceText => OriginalPrice > Price ? Money(OriginalPrice) : "";
    public string DiscountText => OriginalPrice > Price
        ? $"-{(Price == 0 ? 100 : Math.Clamp(Math.Round(100 * (1 - Price!.Value / OriginalPrice!.Value)), 1, 99))}%" : "";

    private string Money(decimal? amount)
    {
        if (amount == null || Currency.Length == 0) return "";
        var culture = CultureInfo.CurrentCulture;
        return Currency == RegionInfo.CurrentRegion.ISOCurrencySymbol
            ? amount.Value.ToString("C", culture)
            : $"{amount.Value:0.####} {Currency}";
    }
}
