using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Universal_x86_Tuning_Utility.Scripts.Intel_Backend;

internal static class IntelTuningCommands
{
    internal static IReadOnlyList<string> Core { get; } = Array.AsReadOnly(new[]
    {
        "intel-pl", "intel-pl1", "intel-pl2", "intel-ratio",
        "intel-volt-cpu", "intel-volt-gpu", "intel-volt-cache", "intel-volt-sa",
        "intel-gt-ratio"
    });

    internal static IReadOnlyList<string> Advanced { get; } = Array.AsReadOnly(new[]
    {
        "intel-vf-core", "intel-vf-ring", "intel-ratio-e", "intel-uncore",
        "intel-tcc-offset", "intel-prefetch-disable", "intel-vr-current"
    });

    internal static bool SupportsCurve(int model) =>
        model is 0xA5 or 0xA6 or 0xA7 or 0x8C or 0x8D or 0x97 or 0x9A or 0xB7 or 0xBA or 0xBF;

    internal static bool SupportsHybridRatios(int model) =>
        model is 0x97 or 0x9A or 0xB7 or 0xBA or 0xBF;

    internal static bool SupportsLegacyVr(int model) =>
        model is 0x3C or 0x3F or 0x45 or 0x46 or 0x3D or 0x47 or 0x4F or 0x56;

    internal static bool SupportsTccOffset(int model) =>
        SupportsCurve(model) || model is 0x4E or 0x5E or 0x8E or 0x9E or 0xAA or 0xAC or 0xC5 or 0xC6;

    internal static bool SupportsPrefetch(int model) =>
        SupportsCurve(model) || model is 0x3C or 0x45 or 0x46 or 0x3D or 0x47 or 0x4E or 0x5E or 0x8E or 0x9E;

    internal static bool IsAvailable(string name, int model) => name switch
    {
        "intel-vf-core" or "intel-vf-ring" => SupportsCurve(model),
        "intel-ratio-e" => SupportsHybridRatios(model),
        "intel-tcc-offset" => SupportsTccOffset(model),
        "intel-prefetch-disable" => SupportsPrefetch(model),
        "intel-vr-current" => SupportsLegacyVr(model),
        _ => Core.Contains(name) || name == "intel-uncore"
    };

    internal static bool IsValid(string name, string value)
    {
        switch (name)
        {
            case "intel-pl":
            {
                if (!TryList(value, ',', 1, 2, 1, 509, out var limits)) return false;
                return limits.Length == 1 || limits[1] >= limits[0];
            }
            case "intel-pl1": case "intel-pl2":
                return Between(value, 1, 509);
            case "intel-ratio": case "intel-ratio-e":
                return TryList(value, '-', 1, 8, 4, 83, out _);
            case "intel-uncore":
                return TryList(value, ',', 2, 2, 4, 83, out var range) && range[0] <= range[1];
            case "intel-volt-cpu": case "intel-volt-gpu": case "intel-volt-cache": case "intel-volt-sa":
                return Between(value, -250, 250);
            case "intel-vf-core": case "intel-vf-ring":
                return TryPoints(value, out _);
            case "intel-tcc-offset": return Between(value, 0, 63);
            case "intel-prefetch-disable": return Between(value, 0, 15);
            case "intel-vr-current": return Between(value, 1, 300);
            case "intel-gt-ratio": return Between(value, 4, 83);
            default: return false;
        }
    }

    internal static bool TryPoints(string value, out (byte Index, int Millivolts)[] points)
    {
        points = Array.Empty<(byte, int)>();
        var tokens = value.Split(',');
        if (tokens.Length is < 1 or > 15) return false;
        var parsed = new (byte, int)[tokens.Length];
        int seen = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            var parts = tokens[i].Split(':');
            if (parts.Length != 2 || !TryInt(parts[0], out var index) || index is < 1 or > 15 ||
                !TryInt(parts[1], out var millivolts) || millivolts is < -250 or > 250 || (seen & (1 << index)) != 0)
                return false;
            seen |= 1 << index;
            parsed[i] = ((byte)index, millivolts);
        }
        points = parsed;
        return true;
    }

    internal static int ParseInt(string value) => int.Parse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);

    internal static int[] ParseList(string value, char separator) =>
        value.Split(separator).Select(ParseInt).ToArray();

    private static bool TryList(string value, char separator, int minimumCount, int maximumCount, int minimum, int maximum, out int[] numbers)
    {
        numbers = Array.Empty<int>();
        var tokens = value.Split(separator);
        if (tokens.Length < minimumCount || tokens.Length > maximumCount) return false;
        var result = new int[tokens.Length];
        for (int i = 0; i < tokens.Length; i++)
            if (!TryInt(tokens[i], out result[i]) || result[i] < minimum || result[i] > maximum) return false;
        numbers = result;
        return true;
    }

    private static bool Between(string value, int minimum, int maximum) =>
        TryInt(value, out int number) && number >= minimum && number <= maximum;

    private static bool TryInt(string value, out int number) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out number);
}
