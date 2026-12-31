using CpuAffinityUtility;
using GameLib.Plugin.RiotGames.Model;
using NvAPIWrapper.Display;
using RyzenSmu;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Universal_x86_Tuning_Utility.Scripts.ASUS;
using Universal_x86_Tuning_Utility.Scripts.AMD_Backend;
using Universal_x86_Tuning_Utility.Scripts.GPUs.AMD;
using Universal_x86_Tuning_Utility.Scripts.GPUs.NVIDIA;
using Universal_x86_Tuning_Utility.Scripts.Intel_Backend;
using Universal_x86_Tuning_Utility.Scripts.Misc;
using Universal_x86_Tuning_Utility.Services;
using Settings = Universal_x86_Tuning_Utility.Properties.Settings;

namespace Universal_x86_Tuning_Utility.Scripts
{
    internal class RyzenAdj_To_UXTU
    {
        [DllImport("powrprof.dll", EntryPoint = "PowerSetActiveOverlayScheme")]
        public static extern uint PowerSetActiveOverlayScheme(Guid OverlaySchemeGuid);

        static string balancedPowerScheme = "00000000-0000-0000-0000-000000000000";
        static string highPerformancePowerScheme = "DED574B5-45A0-4F42-8737-46345C09C238";
        static string powerSaverPowerScheme = "961CC777-2547-4F9D-8174-7D86181b8A7A";

        public static Task Translate(string ryzenAdjString, bool isAutoReapply = false, bool isAutoOC = false, string? appliedName = null, bool localizeAppliedName = false) =>
            TranslateAsync(ryzenAdjString, isAutoReapply, isAutoOC, appliedName, localizeAppliedName);

        public static Task TranslateAsync(string ryzenAdjString, bool isAutoReapply = false, bool isAutoOC = false, string? appliedName = null, bool localizeAppliedName = false) =>
            RunSeriallyAsync(() =>
            {
                TranslateCore(ryzenAdjString, isAutoReapply, isAutoOC, appliedName, localizeAppliedName);
                return true;
            });

        internal static Task ReapplySavedPresetAsync(string commands) =>
            RunSeriallyAsync(() =>
            {
                var game = GamePresetService.Active;
                if (!Settings.Default.isAdaptiveModeRunning && commands == GamePresetService.ReapplyCommands)
                    TranslateCore(commands, true, false, game?.PresetName, game?.LocalizePresetName ?? false,
                        gamePreset: game, reapplySaved: true);
                return true;
            });

        internal static Task SwitchGamePresetAsync(LastAppliedSettings? target) =>
            RunSeriallyAsync(() =>
            {
                if (GamePresetService.Switch(target) is { } preset)
                    TranslateCore(preset.Arguments, false, false, preset.PresetName, preset.LocalizePresetName, gamePreset: preset);
                return true;
            });

        internal static Task TranslateHardwarePresetAsync(string commands, string? appliedName) =>
            RunSeriallyAsync(() =>
            {
                TranslateCore(commands, false, false, appliedName, false, reportHardwareFailures: true);
                return true;
            });

        private static readonly SemaphoreSlim ApplyGate = new(1, 1);

        private static async Task<T> RunSeriallyAsync<T>(Func<T> action)
        {
            await ApplyGate.WaitAsync().ConfigureAwait(false);
            try { return await Task.Run(action).ConfigureAwait(false); }
            finally { ApplyGate.Release(); }
        }

        internal sealed record AutomationApply(string Arguments, string[] Warnings, bool Complete);

        internal static Task<AutomationApply> ApplyFromAutomationAsync(string[] commands, bool fromPreset,
            Action<string>? prepare, Action<string, bool> persist) => RunSeriallyAsync(() =>
        {
            var accepted = new List<string>();
            var warnings = new List<string>();
            var complete = true;
            var pending = new List<string>();

            foreach (var token in commands.Distinct(StringComparer.Ordinal))
            {
                var separator = token.IndexOf('=');
                if (!token.StartsWith("--", StringComparison.Ordinal))
                {
                    warnings.Add($"Invalid tuning parameter: {token}.");
                    complete = false;
                    continue;
                }
                var name = (separator < 0 ? token : token[..separator]).TrimStart('-');
                var value = separator < 0 ? "0" : token[(separator + 1)..];
                if (name == "ASUS-MUX" && fromPreset)
                {
                    warnings.Add("--ASUS-MUX was skipped because it requires confirmation in the GUI.");
                    continue;
                }
                if (!AutomationCommands.IsSupportedRaw(name, value) &&
                    !(fromPreset && (IsPresetParameter(name) || Family.IsZen && RyzenManualTuning.IsManualCommand(name))))
                {
                    if (!fromPreset) throw new ArgumentException($"Unsupported parameter or invalid value: {token}. See --list-parameters.");
                    warnings.Add($"Unsupported parameter or invalid value: {token}.");
                    complete = false;
                    continue;
                }
                pending.Add(token);
            }

            if (pending.Count != 0)
            {
                bool manualTuningFailed = false;
                TranslateCore(string.Join(" ", pending), false, false, null, false, (token, issue, failed) =>
                {
                    if (issue == null) accepted.Add(token);
                    else warnings.Add($"{token}: {issue}");
                    manualTuningFailed |= failed && RyzenManualTuning.IsManualCommand(token.Split('=', 2)[0].TrimStart('-'));
                    complete &= !failed;
                }, prepare, automationPreset: fromPreset);
                if (manualTuningFailed)
                    accepted.RemoveAll(token => RyzenManualTuning.IsManualCommand(token.Split('=', 2)[0].TrimStart('-')));
            }

            var arguments = string.Join(" ", accepted);
            if (arguments.Length != 0) persist(arguments, complete);
            return new AutomationApply(arguments, warnings.ToArray(), complete && arguments.Length != 0);
        });

        private static bool IsPresetParameter(string name) => Family.IsZen && name == "CCD-Affinity" ||
            name is not ("Win-Power" or "Win-CPU" or "ASUS-MUX") && PresetCommandBuilder.IsSharedParameter(name);

        private static void TranslateCore(string ryzenAdjString, bool isAutoReapply, bool isAutoOC, string? appliedName, bool localizeAppliedName,
            Action<string, string?, bool>? automation = null, Action<string>? prepare = null, bool reportHardwareFailures = false,
            bool automationPreset = false, LastAppliedSettings? gamePreset = null, bool reapplySaved = false)
        {
            var previous = AppliedPowerLimits.Current;
            var limits = isAutoReapply || isAutoOC || (automation != null && !automationPreset)
                ? previous : AppliedPowerLimits.Empty;
            bool applied = false;
            try
            {
                if (string.IsNullOrWhiteSpace(ryzenAdjString))
                    return;

                // A manual apply is the user's way to retry commands the firmware refused earlier.
                // Automatic reapply and adaptive undervolt cycles keep the cache so refused commands are not retried.
                if (Family.UsesSmu && !isAutoReapply && !isAutoOC)
                    SMUCommands.ResetRejectedPrereqCommands();

                string normalisedCommands = PresetCommandBuilder.NormalisePresetCommands(ryzenAdjString.Trim());
                string[] ryzenAdjCommands = normalisedCommands
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray();
                string? manualBatchIssue = Family.IsZen
                    ? RyzenManualTuning.ValidateBatch(Family.FAM, ryzenAdjCommands, SMUCommands.Supports) : null;
                var timing = Family.IsSmu8 ? Smu8Commands.ReadStapmTime(ryzenAdjCommands) : default;
                bool manualTuningFailed = false;
                bool smu8Failed = false;

                DiagnosticLogger.LogDebug($"Translate string: {normalisedCommands}");
                foreach (string ryzenAdjCommand in ryzenAdjCommands)
                {
                        if (ryzenAdjCommand == timing.Token) continue;
                        bool smu8Command = false;
                        try
                        {
                            int separatorIndex = ryzenAdjCommand.IndexOf('=');
                            string ryzenAdjCommandString = (separatorIndex >= 0 ? ryzenAdjCommand[..separatorIndex] : ryzenAdjCommand).TrimStart('-');
                            if (gamePreset != null && ryzenAdjCommandString is "UXTUSR" or "ASUS-MUX") continue;
                            string ryzenAdjCommandValueString = separatorIndex >= 0 ? ryzenAdjCommand[(separatorIndex + 1)..] : "0";
                            bool isManualTuning = RyzenManualTuning.IsManualCommand(ryzenAdjCommandString);
                            if (isManualTuning && ryzenAdjCommandString != "disable-oc" &&
                                (manualBatchIssue != null || manualTuningFailed))
                                throw new InvalidOperationException(manualBatchIssue ??
                                    "Manual Ryzen CPU tuning stopped because the firmware did not accept an earlier setting.");

                            prepare?.Invoke(ryzenAdjCommandString);
                            DiagnosticLogger.LogDebug($"Processing: {ryzenAdjCommandString}={ryzenAdjCommandValueString}");

                            if (ryzenAdjCommandString.Contains("UXTUSR"))
                            {
                                UXTUSR(ryzenAdjCommandString, ryzenAdjCommandValueString, automation != null);
                            }
                            else if (ryzenAdjCommandString.Contains("CCD-Affinity"))
                            {
                                CpuAffinityManager.SetGlobalAffinity(Convert.ToInt32(ryzenAdjCommandValueString));
                            }
                            else if (ryzenAdjCommandString.Contains("Win-Power"))
                            {
                                var scheme = ryzenAdjCommandValueString switch
                                {
                                    "0" => powerSaverPowerScheme,
                                    "1" => balancedPowerScheme,
                                    "2" => highPerformancePowerScheme,
                                    _ => null
                                };
                                if (scheme != null && PowerSetActiveOverlayScheme(new Guid(scheme)) is var error && error != 0 && automation != null)
                                    throw new System.ComponentModel.Win32Exception((int)error);
                            }
                            else if (ryzenAdjCommandString.Contains("Win-CPU"))
                            {
                                WindowsProcessorPower.Apply(ryzenAdjCommandValueString, automation != null);
                            }
                            else if (ryzenAdjCommandString.Contains("ASUS"))
                            {
                                if (automation != null)
                                    ApplyAsusPowerOrEco(ryzenAdjCommandString, ryzenAdjCommandValueString);
                                else
                                    AsusWmi(ryzenAdjCommandString, ryzenAdjCommandValueString);
                            }
                            else if (ryzenAdjCommandString.Contains("Refresh-Rate"))
                            {
                                Universal_x86_Tuning_Utility.Scripts.Misc.Display.ApplySettings(Convert.ToInt32(ryzenAdjCommandValueString), automation != null);
                            }
                            else if (ryzenAdjCommandString.Contains("ADLX"))
                            {
                                ADLX(ryzenAdjCommandString, ryzenAdjCommandValueString, automation != null);
                            }
                            else if (ryzenAdjCommandString.Contains("NVIDIA"))
                            {
                                if (NVIDIA(ryzenAdjCommandString, ryzenAdjCommandValueString, automation != null) is int watts)
                                    limits = limits with { GpuWatts = watts };
                            }
                            else if (ryzenAdjCommandString.StartsWith("intel-", StringComparison.Ordinal))
                            {
                                Intel_Management.ApplyCommand(ryzenAdjCommandString, ryzenAdjCommandValueString);
                                limits = limits.WithIntelLimit(ryzenAdjCommandString, ryzenAdjCommandValueString);
                            }
                            else
                            {
                                smu8Command = Family.IsSmu8;
                                if (ryzenAdjCommandString == "tctl-limit")
                                {
                                    ryzenAdjCommandString = "tctl-temp";
                                    if (ulong.TryParse(ryzenAdjCommandValueString, out ulong legacyTemperature) && legacyTemperature >= 1000)
                                        ryzenAdjCommandValueString = (legacyTemperature / 1000).ToString();
                                }

                                if (ryzenAdjCommandString == "apu-skin-temp" && !SupportsApuSkinTemperatureLimit())
                                {
                                    DiagnosticLogger.LogDebug($"APU skin temperature limit is not supported on {Family.FAM}.");
                                    automation?.Invoke(ryzenAdjCommand, "Not supported on this processor.", false);
                                    continue;
                                }

                                uint ryzenAdjCommandValue = Convert.ToUInt32(ryzenAdjCommandValueString);

                                if (ryzenAdjCommandString is "apu-skin-temp" or "dgpu-skin-temp")
                                    ryzenAdjCommandValue = checked(ryzenAdjCommandValue * 256);

                                if (SMUCommands.UseHsmp)
                                {
                                    if (ryzenAdjCommandString == "pbo-scalar" && ryzenAdjCommandValue >= 100)
                                        ryzenAdjCommandValue /= 10;

                                    if (ryzenAdjCommandString is "set-coall" or "set-cogfx")
                                        ryzenAdjCommandValue = ConvertHsmpPsmMargin(ryzenAdjCommandValue);
                                }

                                if (Family.IsZen && !isAutoOC && (automation == null || Application.Current != null) && (ryzenAdjCommandString is "set-coall" or "set-coper" && Settings.Default.isAutoUvCPU ||
                                    ryzenAdjCommandString == "set-cogfx" && Settings.Default.isAutoUviGPU))
                                {
                                    automation?.Invoke(ryzenAdjCommand, "Adaptive undervolting controls this setting.", false);
                                    continue;
                                }

                                if (SMUCommands.applySettings(ryzenAdjCommandString, ryzenAdjCommandValue, timing.Seconds))
                                {
                                    if (ryzenAdjCommandString == "stapm-limit" && timing.Token != null)
                                        automation?.Invoke(timing.Token, null, false);
                                    limits = limits.WithAmdLimit(ryzenAdjCommandString, ryzenAdjCommandValue);
                                    DiagnosticLogger.LogDebug($"SMU applied: {ryzenAdjCommandString}=0x{ryzenAdjCommandValue:X}");
                                }
                                else
                                {
                                    smu8Failed |= smu8Command;
                                    if (smu8Command && reportHardwareFailures)
                                        throw new InvalidOperationException(ryzenAdjCommandString);
                                    if (isManualTuning)
                                        throw new InvalidOperationException("The processor did not accept this manual Ryzen tuning command.");
                                    DiagnosticLogger.LogDebug($"SMU skipped unsupported command: {ryzenAdjCommandString} on {Family.FAM}");
                                    automation?.Invoke(ryzenAdjCommand, "The processor did not accept this command.", true);
                                    continue;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            manualTuningFailed |= RyzenManualTuning.IsManualCommand(ryzenAdjCommand.Split('=', 2)[0].TrimStart('-'));
                            smu8Failed |= smu8Command;
                            if (reportHardwareFailures && smu8Command)
                                throw new InvalidOperationException("The processor did not accept this setting.", ex);
                            if (reportHardwareFailures && (manualTuningFailed || ryzenAdjCommand.StartsWith("--intel-", StringComparison.Ordinal)))
                                throw new InvalidOperationException($"{ryzenAdjCommand}: {ex.Message}", ex);
                            automation?.Invoke(ryzenAdjCommand, ex.Message, true);
                            DiagnosticLogger.LogError(ex, $"Failed to process command: {ryzenAdjCommand}");
                            continue;
                        }
                        applied = true;
                        automation?.Invoke(ryzenAdjCommand, null, false);
                }

                if (applied && gamePreset == null && !isAutoOC && !isAutoReapply)
                    GamePresetService.Release();

                if (applied && !isAutoOC && automation == null && !manualTuningFailed && !smu8Failed)
                {
                    LastAppliedSettingsService.Update(normalisedCommands, appliedName, localizeAppliedName,
                        gamePreset?.FromAutomation == true, isGlobal: gamePreset == null && (!isAutoReapply || reapplySaved)
                            && normalisedCommands != "--disable-oc", reapply: isAutoReapply);
                }
            }
            catch (Exception ex)
            {
                if (automation != null || reportHardwareFailures) throw;
                DiagnosticLogger.LogError(ex, "Failed to translate RyzenAdj command string");
            }
            finally
            {
                if (applied && limits != previous) AppliedPowerLimits.Publish(limits);
            }
        }

        private static bool SupportsApuSkinTemperatureLimit() =>
            Family.FAM is Family.RyzenFamily.Renoir
                or Family.RyzenFamily.Lucienne
                or Family.RyzenFamily.Cezanne_Barcelo
                or Family.RyzenFamily.VanGogh
                or Family.RyzenFamily.Rembrandt
                or Family.RyzenFamily.Mendocino
                or Family.RyzenFamily.PhoenixPoint
                or Family.RyzenFamily.PhoenixPoint2
                or Family.RyzenFamily.HawkPoint
                or Family.RyzenFamily.HawkPoint2;

        private static uint ConvertHsmpPsmMargin(uint value)
        {
            int margin = (value & 0x80000) != 0
                ? (int)value - 0x100000
                : (int)value;
            return unchecked((ushort)(short)Math.Clamp(margin, short.MinValue, short.MaxValue));
        }

        private static void ADLX(string command, string value, bool strict)
        {
            try
            {
                DiagnosticLogger.LogDebug($"ADLX: {command}={value}");
                string[] variables = value.Split('-');

                if (command == "ADLX-Lag") ADLXBackend.SetAntiLag(int.Parse(variables[0]), bool.Parse(variables[1]));
                if (command == "ADLX-Boost") ADLXBackend.SetBoost(int.Parse(variables[0]), bool.Parse(variables[1]), int.Parse(variables[2]));
                if (command == "ADLX-RSR")
                {
                    ADLXBackend.SetRSR(bool.Parse(variables[0]));
                    ADLXBackend.SetRSRSharpness(int.Parse(variables[1]));
                }
                if (command == "ADLX-Chill") ADLXBackend.SetChill(int.Parse(variables[0]), bool.Parse(variables[1]), int.Parse(variables[2]), int.Parse(variables[3]));
                if (command == "ADLX-Sync") ADLXBackend.SetEnhancedSync(int.Parse(variables[0]), bool.Parse(variables[1]));
                if (command == "ADLX-ImageSharp") ADLXBackend.SetImageSharpning(int.Parse(variables[0]), bool.Parse(variables[1]), int.Parse(variables[2]));
            }
            catch (Exception ex)
            {
                if (strict) throw;
                DiagnosticLogger.LogError(ex, "Failed to apply ADLX settings");
            }
        }

        private static void UXTUSR(string command, string value, bool strict)
        {
            try
            {
                DiagnosticLogger.LogDebug($"UXTUSR: {command}={value}");
                if (command == "UXTUSR")
                    SuperResolutionService.Apply(value);
            }
            catch (Exception ex)
            {
                if (strict) throw;
                DiagnosticLogger.LogError(ex, "Failed to apply UXTUSR settings");
            }
        }

        private static int? NVIDIA(string command, string value, bool strict)
        {
            try
            {
                DiagnosticLogger.LogDebug($"NVIDIA: {command}={value}");
                if (command != "NVIDIA-Clocks") return null;
                if (!NvidiaClockSettings.TryParse(value, out var clocks))
                    throw new FormatException("Invalid NVIDIA clock settings.");

                if (clocks.Maximum is int maximum) NvTuning.SetMaxGPUClock(maximum);
                NvTuning.SetClocks(clocks.CoreOffset, clocks.MemoryOffset);
                if (clocks.PowerWatts is not > 0) return null;
                NvTuning.SetPowerLimit(clocks.PowerWatts.Value, out var confirmedWatts);
                return confirmedWatts;
            }
            catch (Exception ex)
            {
                if (strict) throw;
                DiagnosticLogger.LogError(ex, "Failed to apply NVIDIA clocks");
            }
            return null;
        }

        private static void ApplyAsusPowerOrEco(string command, string value)
        {
            var wmi = App.wmi ?? throw new InvalidOperationException("ASUS WMI is unavailable.");
            if (command == "ASUS-Eco")
            {
                wmi.SetGPUEco(bool.Parse(value) ? 1 : 0);
                return;
            }

            var id = App.product.Contains("ROG") || App.product.Contains("TUF") ? ASUSWmi.PerformanceMode : ASUSWmi.VivoBookMode;
            var mode = value switch
            {
                "1" => ASUSWmi.AsusMode.Silent,
                "2" => ASUSWmi.AsusMode.Balanced,
                "3" => ASUSWmi.AsusMode.Turbo,
                _ => throw new ArgumentException("Invalid ASUS power mode.")
            };
            if (wmi.DeviceGet(id) != (int)mode) wmi.DeviceSet(id, (int)mode, "PowerMode");
        }

        static bool isMessageBoxOpen = false, isUpdatingUltiMode = false;
        private static async void AsusWmi(string command, string value)
        {
            try
            {
                DiagnosticLogger.LogDebug($"AsusWmi: {command}={value}");
                uint id = 0;
                int mode = 0;
                if (command == "ASUS-Power")
                {
                    if (App.product.Contains("ROG") || App.product.Contains("TUF")) id = ASUSWmi.PerformanceMode;
                    else id = ASUSWmi.VivoBookMode;

                    mode = (int)ASUSWmi.AsusMode.Balanced;
                    if(value == "1") mode = (int)ASUSWmi.AsusMode.Silent;
                    else if (value == "2") mode = (int)ASUSWmi.AsusMode.Balanced;
                    else if (value == "3") mode = (int)ASUSWmi.AsusMode.Turbo;
                    if (App.wmi.DeviceGet(id) != mode) App.wmi.DeviceSet(id, mode, "PowerMode");
                }
                if(command == "ASUS-Eco")
                {
                    if(value.ToLower() == "true") App.wmi.SetGPUEco(1);
                    else App.wmi.SetGPUEco(0);
                }
                if (command == "ASUS-MUX")
                {
                    if (!isMessageBoxOpen && !isUpdatingUltiMode)
                    {
                        if (App.product.Contains("ROG") || App.product.Contains("TUF")) id = ASUSWmi.GPUMux;
                        else id = ASUSWmi.GPUMuxVivo;

                        int mux = App.wmi.DeviceGet(id);
                        if (mux > 0 && value.ToLower() == "true")
                        {
                            isMessageBoxOpen = true;

                            var messageBox = new Wpf.Ui.Controls.MessageBox();

                            messageBox.Title = LocalizationService.Get("GPU Ultimate Mode");
                            messageBox.Content = LocalizationService.Get("Switching the GPU to Ultimate Mode requires a restart to take effect!");
                            messageBox.PrimaryButtonText = LocalizationService.Get("Restart");
                            messageBox.CloseButtonText = LocalizationService.Get("Cancel");

                            if (await messageBox.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary)
                                RestartWithMuxMode(id, 0);
                            else
                                isMessageBoxOpen = false;


                        }
                        else if (mux < 1 && mux > -1 && value.ToLower() == "false")
                        {
                            isMessageBoxOpen = true;

                            var messageBox = new Wpf.Ui.Controls.MessageBox();

                            messageBox.Title = LocalizationService.Get("GPU Ultimate Mode");
                            messageBox.Content = LocalizationService.Get("Disabling GPU Ultimate Mode requires a restart to take effect!");
                            messageBox.PrimaryButtonText = LocalizationService.Get("Restart");
                            messageBox.CloseButtonText = LocalizationService.Get("Cancel");

                            if (await messageBox.ShowDialogAsync() == Wpf.Ui.Controls.MessageBoxResult.Primary)
                                RestartWithMuxMode(id, 1);
                            else
                                isMessageBoxOpen = false;
                        }
                    }
                }
            } 
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed to apply ASUS WMI settings");
            }
        }

        private static void RestartWithMuxMode(uint id, int mode)
        {
            App.wmi.DeviceSet(id, mode, "MUX");
            isMessageBoxOpen = false;
            isUpdatingUltiMode = true;
            Process.Start("shutdown", "/r /t 1");
        }

    }
}
