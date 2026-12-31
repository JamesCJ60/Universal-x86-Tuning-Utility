using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

public static partial class GameStoreService
{
    private static async Task<GameRequirements?> MicrosoftRequirementsAsync(string name, string key,
        IReadOnlyList<GameStoreOffer>? offers, CancellationToken token)
    {
        var request = new Request(name, GameStoreSection.Highlights, token);
        var known = offers?.FirstOrDefault(o => o.Store is Microsoft or Pass && ProductId(o.Id));
        var ids = known != null ? new[] { known.Id } :
            (await MicrosoftSearchAsync(request).ConfigureAwait(false)).Take(4).ToArray();
        if (ids.Length == 0) return null;

        var url = $"https://displaycatalog.mp.microsoft.com/v7.0/products?bigIds={string.Join(",", ids)}&market={request.Country}" +
                  "&languages=en-US,neutral&fieldsTemplate=Details&platformdependencyname=windows.desktop";
        using var document = await ReadAsync(url, token).ConfigureAwait(false);
        foreach (var product in Items(At(document.RootElement, "Products")))
        {
            token.ThrowIfCancellationRequested();
            if (!ids.Contains(Text(product, "ProductId"), StringComparer.OrdinalIgnoreCase) ||
                Text(product, "ProductKind") is not ("Game" or "GameBundle") ||
                !Items(At(product, "LocalizedProperties")).Any(local => EditionKey(Text(local, "ProductTitle")) == key)) continue;

            foreach (var entry in Items(At(product, "DisplaySkuAvailabilities")))
            {
                var sku = At(entry, "Sku");
                var properties = At(sku, "Properties");
                var hardware = At(properties, "HardwareProperties");
                if (hardware.ValueKind != JsonValueKind.Object ||
                    Text(sku, "SkuType").ToLowerInvariant() is not ("full" or "bundle" or "") ||
                    At(properties, "IsTrial").ValueKind == JsonValueKind.True ||
                    At(properties, "IsSubscription").ValueKind == JsonValueKind.True ||
                    !HasDesktopVersion(entry)) continue;
                var specs = StoreSpecs(MicrosoftSpec(hardware, "Minimum"), MicrosoftSpec(hardware, "Recommended"),
                    GameRequirementSource.Microsoft);
                if (specs != null) return specs;
            }
        }
        return null;
    }

    private static bool HasDesktopVersion(JsonElement entry)
    {
        static bool Desktop(JsonElement item) =>
            Text(item, "PlatformName").ToLowerInvariant() is "windows.desktop" or "windows.universal";

        var packages = Items(At(entry, "Sku", "Properties", "Packages"));
        var platforms = packages.SelectMany(package => Items(At(package, "PlatformDependencies")));
        if (platforms.Any()) return platforms.Any(Desktop);
        return Items(At(entry, "Availabilities")).Any(availability =>
            Items(At(availability, "Conditions", "ClientConditions", "AllowedPlatforms")).Any(Desktop));
    }

    private static GameSystemSpec MicrosoftSpec(JsonElement hardware, string tier)
    {
        string Field(string name)
        {
            var value = At(hardware, tier + name);
            return value.ValueKind == JsonValueKind.String ? ShopText(value.ToString()) : "";
        }

        var fields = new Dictionary<string, string>
        {
            ["Processor"] = Field("Processor"),
            ["Graphics"] = Field("Graphics")
        };
        foreach (var item in Items(At(hardware, tier + "Hardware")))
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var value = item.ToString().Trim();
            if (GameMemory.Gigabytes(value) != null && Regex.IsMatch(value, @"\b(?:RAM|system memory)\b", ShopOptions) &&
                !Regex.IsMatch(value, @"\b(?:video|graphics|dedicated|GPU)\b", ShopOptions))
                fields.TryAdd("Memory", value);
        }
        return WindowsSpec(fields);
    }
}
