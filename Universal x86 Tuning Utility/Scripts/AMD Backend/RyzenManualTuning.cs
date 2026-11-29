using System;
using System.Collections.Generic;
using System.Globalization;
using static Universal_x86_Tuning_Utility.Scripts.Family.RyzenFamily;

namespace Universal_x86_Tuning_Utility.Scripts.AMD_Backend;

internal static class RyzenManualTuning
{
    private enum VoltageEncoding { Unsupported, Svi2, Am5, Millivolts }

    private static VoltageEncoding GetEncoding(Family.RyzenFamily family) => family switch
    {
        SummitRidge or PinnacleRidge or Matisse or Vermeer
            or Renoir or Lucienne or Cezanne_Barcelo => VoltageEncoding.Svi2,
        Raphael or DragonRange or GraniteRidge or FireRange => VoltageEncoding.Am5,
        Medusa1 or Medusa2 or OlympicRidge => VoltageEncoding.Millivolts,
        _ => VoltageEncoding.Unsupported
    };

    internal static bool SupportsVoltage(Family.RyzenFamily family) => GetEncoding(family) != VoltageEncoding.Unsupported;
    internal static bool SupportsClock(Family.RyzenFamily family) =>
        SupportsVoltage(family) || family is Rembrandt or PhoenixPoint or Mendocino;

    internal static bool IsManualCommand(string name) =>
        name is "oc-clk" or "per-core-oc-clk" or "oc-volt" or "enable-oc" or "disable-oc";

    internal static bool SupportsParameter(Family.RyzenFamily family, string name) => name switch
    {
        "oc-volt" => SupportsVoltage(family),
        "oc-clk" or "per-core-oc-clk" or "enable-oc" => SupportsClock(family),
        _ => true
    };

    internal static bool TryEncodeVoltage(Family.RyzenFamily family, double millivolts, out uint code)
    {
        code = 0;
        if (!double.IsFinite(millivolts) || millivolts is < 512 or > 1450 || millivolts != Math.Truncate(millivolts))
            return false;

        var encoding = GetEncoding(family);
        int mv = (int)millivolts;
        code = encoding switch
        {
            VoltageEncoding.Svi2 => (uint)(((1550 - mv) * 4 + 24) / 25),
            VoltageEncoding.Am5 => (uint)((mv + 4875) / 5),
            VoltageEncoding.Millivolts => (uint)mv,
            _ => 0
        };
        return code != 0;
    }

    internal static bool IsValidCommand(Family.RyzenFamily family, string name, uint value) => name switch
    {
        "oc-volt" => TryEncodeVoltage(family, 512, out uint lowerCode) &&
            TryEncodeVoltage(family, 1450, out uint upperCode) &&
            value >= Math.Min(lowerCode, upperCode) && value <= Math.Max(lowerCode, upperCode),
        "oc-clk" => SupportsClock(family) && value is >= 400 and <= 8000,
        "per-core-oc-clk" => SupportsClock(family) && (value & 0xFFFFF) is >= 400 and <= 8000,
        "enable-oc" => SupportsClock(family) && value == 0,
        "disable-oc" => value == 0,
        _ => false
    };

    internal static string? ValidateBatch(Family.RyzenFamily family, IEnumerable<string> tokens, Func<string, bool> supports)
    {
        bool hasVoltage = false;
        bool hasClock = false;
        bool enabled = false;
        foreach (string token in tokens)
        {
            int separator = token.IndexOf('=');
            string name = (separator < 0 ? token : token[..separator]).TrimStart('-');
            if (!IsManualCommand(name))
                continue;

            string input = separator < 0 ? "0" : token[(separator + 1)..];
            if (!supports(name) || !uint.TryParse(input, NumberStyles.None, CultureInfo.InvariantCulture, out uint value) ||
                !IsValidCommand(family, name, value))
                return $"Invalid or unsupported manual Ryzen tuning parameter: {token}.";

            if (name == "disable-oc")
            {
                hasVoltage = hasClock = enabled = false;
                continue;
            }

            if (enabled)
                return "Set manual Ryzen CPU clocks and voltage before enabling manual mode.";
            if ((name == "oc-volt" && hasVoltage) || (name == "oc-clk" && hasClock))
                return "Specify only one static CPU voltage and one all-core clock per manual tuning request.";
            if (name == "enable-oc")
            {
                if (!hasClock || (SupportsVoltage(family) && !hasVoltage))
                    return "Set a CPU clock and, where supported, a voltage in the same request before enabling manual mode.";
                enabled = true;
            }
            hasVoltage |= name == "oc-volt";
            hasClock |= name is "oc-clk" or "per-core-oc-clk";
        }
        return null;
    }

    internal static string BuildCommands(Family.RyzenFamily family, double clock, double millivolts)
    {
        if (!SupportsClock(family))
            throw new InvalidOperationException("Manual Ryzen CPU tuning is not supported on this processor.");
        if (!double.IsFinite(clock) || clock is < 400 or > 8000 || clock != Math.Truncate(clock))
            throw new ArgumentException("Enter a whole CPU clock between 400 and 8000 MHz.");

        string voltage = "";
        if (SupportsVoltage(family))
        {
            if (!TryEncodeVoltage(family, millivolts, out uint code))
                throw new ArgumentException("Enter a whole CPU voltage between 512 and 1450 mV.");
            voltage = FormattableString.Invariant($"--oc-volt={code} ");
        }

        return voltage + "--oc-clk=" + ((uint)clock).ToString(CultureInfo.InvariantCulture) + " --enable-oc ";
    }
}
