using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Universal_x86_Tuning_Utility.Scripts.Misc;

namespace Universal_x86_Tuning_Utility.Scripts
{
    internal static class WindowsProcessorPower
    {
        private static readonly object Sync = new();

        public static void Apply(string value, bool strict = false)
        {
            var values = value.Split(',');
            if ((values.Length != 4 && values.Length != 6 && values.Length != 7) ||
                !int.TryParse(values[0], out var boostMode) ||
                !int.TryParse(values[1], out var maximumState) ||
                !int.TryParse(values[2], out var maximumFrequency) ||
                !int.TryParse(values[3], out var energyPreference) || (strict && values.Any(item => !int.TryParse(item, out _))))
            {
                if (strict) throw new ArgumentException("Invalid Windows processor power settings.");
                return;
            }

            var minimumState = values.Length == 6 && int.TryParse(values[4], out var parsedMinimumState)
                ? parsedMinimumState
                : -1;
            var minimumUnparkedCores = values.Length == 6 && int.TryParse(values[5], out var parsedMinimumUnparkedCores)
                ? parsedMinimumUnparkedCores
                : -1;
            if (values.Length == 7 && int.TryParse(values[5], out parsedMinimumUnparkedCores))
            {
                minimumUnparkedCores = parsedMinimumUnparkedCores;
            }
            var maximumUnparkedCores = values.Length == 7 && int.TryParse(values[6], out var parsedMaximumUnparkedCores)
                ? parsedMaximumUnparkedCores
                : -1;

            if (minimumState >= 0 && maximumState >= 0)
            {
                minimumState = Math.Min(minimumState, maximumState);
            }
            if (minimumUnparkedCores >= 0 && maximumUnparkedCores >= 0)
            {
                minimumUnparkedCores = Math.Min(minimumUnparkedCores, maximumUnparkedCores);
            }

            lock (Sync)
            {
                ApplySetting("PERFBOOSTMODE", boostMode, 0, 6, strict);
                ApplySetting("PROCTHROTTLEMIN", minimumState, 0, 100, strict);
                ApplySetting("PROCTHROTTLEMAX", maximumState, 1, 100, strict);
                ApplySetting("PROCFREQMAX", maximumFrequency, 100, 64000, strict);
                ApplySetting("PERFEPP", energyPreference, 0, 100, strict);
                ApplySetting("CPMINCORES", minimumUnparkedCores, 0, 100, strict);
                ApplySetting("CPMAXCORES", maximumUnparkedCores, 0, 100, strict);
                RunPowerCfg(strict, "/setactive", "SCHEME_CURRENT");
            }
        }

        private static void ApplySetting(string alias, int value, int minimum, int maximum, bool strict)
        {
            if (value < 0)
            {
                return;
            }

            value = Math.Clamp(value, minimum, maximum);
            RunPowerCfg(strict, "/setacvalueindex", "SCHEME_CURRENT", "SUB_PROCESSOR", alias, value.ToString());
            RunPowerCfg(strict, "/setdcvalueindex", "SCHEME_CURRENT", "SUB_PROCESSOR", alias, value.ToString());
        }

        private static void RunPowerCfg(bool strict, params string[] arguments)
        {
            try
            {
                var startInfo = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "powercfg.exe"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };

                foreach (var argument in arguments)
                {
                    startInfo.ArgumentList.Add(argument);
                }

                using var process = Process.Start(startInfo);
                if (process == null)
                {
                    return;
                }

                if (!process.WaitForExit(5000) && strict)
                    throw new TimeoutException("Windows did not confirm the power configuration change.");
                if (process.HasExited && process.ExitCode != 0)
                {
                    var error = $"powercfg exited with code {process.ExitCode}: {process.StandardError.ReadToEnd()}";
                    if (strict) throw new InvalidOperationException(error.Trim());
                    DiagnosticLogger.LogDebug(error);
                }
            }
            catch (Exception ex)
            {
                if (strict) throw;
                DiagnosticLogger.LogError(ex, "Failed to apply Windows processor power settings");
            }
        }
    }
}
