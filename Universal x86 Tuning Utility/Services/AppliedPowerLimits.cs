using System;
using System.Globalization;
using Universal_x86_Tuning_Utility.Scripts.GPUs.NVIDIA;
using Universal_x86_Tuning_Utility.Scripts.Intel_Backend;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed record AppliedPowerLimits
{
    internal static readonly AppliedPowerLimits Empty = new();
    private static volatile AppliedPowerLimits current = Empty;
    internal static AppliedPowerLimits Current => current;
    internal static void Publish(AppliedPowerLimits limits) => current = limits;

    private double? Package { get; init; }
    private double? Stapm { get; init; }
    private double? Slow { get; init; }
    private double? ApuSlow { get; init; }
    internal double? CpuWatts => Minimum(Minimum(Package, Stapm), Minimum(Slow, ApuSlow));
    internal double? GpuWatts { get; init; }

    private static double? Minimum(double? a, double? b) =>
        a.HasValue && b.HasValue ? Math.Min(a.Value, b.Value) : a ?? b;

    internal static AppliedPowerLimits FromCommands(string? commands)
    {
        if (string.IsNullOrWhiteSpace(commands)) return Empty;
        var limits = Empty;
        foreach (var token in commands.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = token.IndexOf('=');
            if (separator <= 2 || !token.StartsWith("--", StringComparison.Ordinal)) continue;
            var command = token[2..separator];
            var value = token[(separator + 1)..];
            if (command is "intel-pl" or "intel-pl1")
            {
                if (IntelTuningCommands.IsValid(command, value))
                    limits = limits.WithIntelLimit(command, value);
            }
            else if (command == "NVIDIA-Clocks")
            {
                if (NvidiaClockSettings.TryParse(value, out var clocks) && clocks.PowerWatts is > 0)
                    limits = limits with { GpuWatts = clocks.PowerWatts };
            }
            else if (uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var milliwatts))
                limits = limits.WithAmdLimit(command, milliwatts);
        }
        return limits;
    }

    internal AppliedPowerLimits WithAmdLimit(string command, uint milliwatts)
    {
        double? watts = milliwatts > 0 ? milliwatts / 1000d : null;
        return command switch
        {
            "stapm-limit" => this with { Stapm = watts },
            "slow-limit" => this with { Slow = watts },
            "apu-slow-limit" => this with { ApuSlow = watts },
            "ppt-limit" => this with { Package = watts },
            _ => this
        };
    }

    internal AppliedPowerLimits WithIntelLimit(string command, string value)
    {
        if (command is not ("intel-pl" or "intel-pl1")) return this;
        var comma = value.IndexOf(',');
        return this with { Package = IntelTuningCommands.ParseInt(comma < 0 ? value : value[..comma]) };
    }
}
