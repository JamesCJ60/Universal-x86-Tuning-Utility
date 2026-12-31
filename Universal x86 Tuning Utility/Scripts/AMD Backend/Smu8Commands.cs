using System;
using System.Globalization;
using System.Linq;

namespace Universal_x86_Tuning_Utility.Scripts.AMD_Backend;

internal static class Smu8Commands
{
    internal const int MaximumTemperature = 95;
    internal static int MaximumPower => Family.FAM == Family.RyzenFamily.StoneyRidge ? 15 :
        Family.PackageType is 2 or 3 ? 65 : 35;
    internal const int MaximumTime = 180;

    internal static bool IsValid(string command, uint value) => command switch
    {
        "tctl-temp" => value is >= 10 and <= MaximumTemperature,
        "tctl-limit" => IsValid("tctl-temp", value >= 1000 ? value / 1000 : value),
        "stapm-limit" or "fast-limit" or "slow-limit" => value >= 5000 && value <= MaximumPower * 1000,
        "stapm-time" => value <= MaximumTime,
        "set-coall" or "set-cogfx" => Smu8Margin.TryDecode(value, out _),
        "power-saving" or "max-performance" => value == 0,
        _ => false
    };

    internal static bool TryPrepare(string command, uint value, uint seconds, out uint[] arguments)
    {
        arguments = Array.Empty<uint>();
        if (!IsValid(command, value) || command == "stapm-time" || seconds > MaximumTime)
            return false;

        arguments = new uint[6];
        arguments[0] = value;
        switch (command)
        {
            case "tctl-temp":
                arguments[0] *= 1000;
                break;
            case "slow-limit":
                arguments[1] = value;
                break;
            case "stapm-limit" when seconds > 0:
                arguments[1] = 2;
                arguments[2] = seconds * 1000;
                break;
            case "set-cogfx":
                return Smu8Margin.TryDecode(value, out int offset) && Smu8Margin.TryBuildGpu(offset, out arguments[0]);
        }
        return true;
    }

    internal static (string? Token, uint Seconds) ReadStapmTime(string[] commands)
    {
        const string prefix = "--stapm-time=";
        string? token = null;
        uint seconds = 0;
        foreach (string command in commands)
        {
            if (!command.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (token != null || !uint.TryParse(command.AsSpan(prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out seconds) || seconds > MaximumTime)
                throw new ArgumentException("Specify one STAPM time between 0 and 180 seconds.");
            token = command;
        }
        if (token != null && commands.Count(command => command.StartsWith("--stapm-limit=", StringComparison.Ordinal)) != 1)
            throw new ArgumentException("STAPM time requires a single STAPM power limit.");
        return (token, seconds);
    }

    internal static string PowerLimits(int temperature, int milliwatts)
    {
        int limit = Math.Clamp(milliwatts, 5000, MaximumPower * 1000);
        int target = Math.Clamp(temperature, 10, MaximumTemperature);
        return $"--tctl-temp={target} --stapm-limit={limit} --fast-limit={limit} --slow-limit={limit} ";
    }
}
