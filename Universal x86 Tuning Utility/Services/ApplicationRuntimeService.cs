using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Microsoft.Win32;
using AutoOC.Controllers;
using AutoOC.Monitors;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.Misc;

namespace Universal_x86_Tuning_Utility.Services;
public sealed class ApplicationRuntimeService : IDisposable
{
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _misc = new();
    private readonly DispatcherTimer autoReapply = new();
    private readonly List<Task> _pending = new();
    private bool _started, _stopping, _reapplying;
    private bool _startupApplyPending = true;
    private bool _automaticTuningSuppressed;
    private readonly IPresetCatalogService _presets;
    public ApplicationRuntimeService(IPresetCatalogService presets)
    {
        GamePresetService.Suspended = true;
        _presets = presets;
        _misc.Interval = TimeSpan.FromSeconds(1);
        _misc.Tick += (_, _) => Track(RunMiscAsync());
        autoReapply.Tick += (_, _) => Track(RunReapplyAsync());
    }
    public Task StartAsync()
    {
        if (_started || _stopping) return Task.CompletedTask;
        _started = true;
        Settings.Default.PropertyChanged += OnSettingChanged;
        SystemEvents.PowerModeChanged += PowerModeChanged;
        var startup = ApplyOnStartAsync();
        Track(startup);
        return startup;
    }
    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(Settings.AutoReapply) or nameof(Settings.AutoReapplyTime)
            or nameof(Settings.isAdaptiveModeRunning) or nameof(Settings.isAutoUvCPU) or nameof(Settings.isAutoUviGPU) or null or ""))
            return;

        if (_dispatcher.CheckAccess()) UpdateTimers();
        else if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(new Action(UpdateTimers));
    }

    private void UpdateTimers()
    {
        if (_stopping || _startupApplyPending || _automaticTuningSuppressed) return;
        var settings = Settings.Default;
        _misc.IsEnabled = Family.IsZen && (settings.isAutoUvCPU || settings.isAutoUviGPU) ||
            cpuController != null || iGpuController != null || monitor != null;
        var interval = TimeSpan.FromSeconds(Math.Max(1, settings.AutoReapplyTime));
        if (autoReapply.Interval != interval) autoReapply.Interval = interval;
        autoReapply.IsEnabled = settings.AutoReapply && !settings.isAdaptiveModeRunning;
    }

    private void Track(Task task)
    {
        _pending.RemoveAll(t => t.IsCompleted);
        if (!task.IsCompletedSuccessfully) _pending.Add(task);
    }
    private async Task RunMiscAsync()
    {
        if (_stopping || _startupApplyPending || _automaticTuningSuppressed ||
            Interlocked.Exchange(ref miscTickRunning, 1) != 0) return;
        try { await MiscAsync(); }
        finally
        {
            Interlocked.Exchange(ref miscTickRunning, 0);
            if (monitor == null) UpdateTimers();
        }
    }
    private async Task RunReapplyAsync()
    {
        if (_stopping || _reapplying) return;
        _reapplying = true;
        try { await ReapplyAsync(); }
        finally { _reapplying = false; }
    }
    private void PowerModeChanged(object sender, PowerModeChangedEventArgs args)
    {
        if (_stopping || _dispatcher.HasShutdownStarted) return;
        _dispatcher.BeginInvoke(new Action(() => { if (!_stopping) Track(ApplyPowerModeAsync(args)); }));
    }
    public async Task StopAsync()
    {
        Dispose();
        await Task.WhenAll(_pending.ToArray());
        await GamePresetService.UpdateAsync(null);
        await DisableCpuUndervoltAsync();
        await DisableIgpuUndervoltAsync();
        if ((object?)monitor is IDisposable disposable) disposable.Dispose();
        else monitor?.GetType().GetMethod("Stop", Type.EmptyTypes)?.Invoke(monitor, null);
        monitor = null;
    }
    public void Dispose()
    {
        _stopping = true;
        GamePresetService.Suspended = true;
        _misc.Stop(); autoReapply.Stop();
        Settings.Default.PropertyChanged -= OnSettingChanged;
        SystemEvents.PowerModeChanged -= PowerModeChanged;
    }
        private async Task ApplyOnStartAsync()
        {
            try
            {
                if (!Settings.Default.ApplyOnStart || string.IsNullOrWhiteSpace(Settings.Default.CommandString))
                    return;

                var savedCommands = Settings.Default.CommandString;
                if (!string.IsNullOrWhiteSpace(Settings.Default.acCommandString) || !string.IsNullOrWhiteSpace(Settings.Default.dcCommandString))
                    await Task.Run(GetBatteryStatus);

                bool isCharging = statuscode is 2 or 6 or 7 or 8;
                string commands = savedCommands;
                string? preset = null;

                if (isCharging && !string.IsNullOrWhiteSpace(Settings.Default.acCommandString))
                {
                    commands = Settings.Default.acCommandString;
                    preset = Settings.Default.acPreset;
                }
                else if (!isCharging && !string.IsNullOrWhiteSpace(Settings.Default.dcCommandString))
                {
                    commands = Settings.Default.dcCommandString;
                    preset = Settings.Default.dcPreset;
                }

                if (Family.SupportsPowerLimits && ContainsRiskyUndervolt(commands))
                {
                    ToastNotification.ShowToastNotification(
                        LocalizationService.Get("Start-up tuning delayed"),
                        LocalizationService.Get("Hold Shift within 10 seconds to skip saved Curve Optimiser and Intel undervolt settings for this session."));

                    for (int elapsed = 0; elapsed < 100; elapsed++)
                    {
                        if (IsShiftPressed())
                        {
                            _automaticTuningSuppressed = true;
                            ToastNotification.ShowToastNotification(
                                LocalizationService.Get("Automatic tuning skipped"),
                                LocalizationService.Get("Saved Curve Optimiser and Intel undervolt settings will not be applied automatically during this session."));
                            return;
                        }

                        if (_stopping) return;
                        await Task.Delay(100);
                    }
                }

                if (!string.Equals(savedCommands, Settings.Default.CommandString, StringComparison.Ordinal))
                    return;

                Settings.Default.CommandString = commands;
                Settings.Default.Save();

                if (!string.IsNullOrWhiteSpace(preset))
                {
                    await TranslatePresetAsync(commands, preset);
                    ToastNotification.ShowToastNotification(
                        isCharging ? "Charge Preset Applied!" : "Discharge Preset Applied!",
                        isCharging ? "Your charge preset settings have been applied!" : "Your discharge preset settings have been applied!");
                }
                else
                {
                    await RyzenAdj_To_UXTU.TranslateAsync(commands);
                    ToastNotification.ShowToastNotification("Settings Reapplied!", "Your last applied settings have been reapplied!");
                }
            }
            finally
            {
                _startupApplyPending = false;
                GamePresetService.Suspended = _stopping || _automaticTuningSuppressed;
                UpdateTimers();
            }
        }

        private static bool ContainsRiskyUndervolt(string commands) =>
            commands.Contains("--set-coall=", StringComparison.OrdinalIgnoreCase) ||
            commands.Contains("--set-coper=", StringComparison.OrdinalIgnoreCase) ||
            commands.Contains("--set-cogfx=", StringComparison.OrdinalIgnoreCase) ||
            (commands.Contains("--intel-volt-", StringComparison.OrdinalIgnoreCase) ||
             commands.Contains("--intel-vf-", StringComparison.OrdinalIgnoreCase));

        private static bool IsShiftPressed() => (GetAsyncKeyState(0x10) & 0x8000) != 0;

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int virtualKey);


        private InstabilityMonitor? monitor;
        private AdaptiveUndervoltController? cpuController;
        private AdaptiveUndervoltController? iGpuController;

        int lastCPUUVOffset = 0;
        int lastiGPUUVOffset = 0;
        private int miscTickRunning;

        private async Task MiscAsync()
        {
            try
            {
                try
                {
                    await ProcessCpuUndervoltAsync();
                }
                catch (Exception ex)
                {
                    DiagnosticLogger.LogError(ex, "Failed during adaptive CPU undervolt tick");
                }

                try
                {
                    await ProcessIgpuUndervoltAsync();
                }
                catch (Exception ex)
                {
                    DiagnosticLogger.LogError(ex, "Failed during adaptive iGPU undervolt tick");
                }

                if (!Settings.Default.isAutoUvCPU &&
                    !Settings.Default.isAutoUviGPU &&
                    cpuController == null &&
                    iGpuController == null &&
                    monitor != null)
                {
                    var stoppedMonitor = (object)monitor;
                    monitor = null;
                    if (stoppedMonitor is IDisposable disposable)
                        disposable.Dispose();
                    else
                        stoppedMonitor.GetType().GetMethod("Stop", Type.EmptyTypes)?.Invoke(stoppedMonitor, null);
                }
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed to release the adaptive undervolt monitor");
            }
        }

        private async Task ProcessCpuUndervoltAsync()
        {
            try
            {
                if (!Family.IsZen || !Settings.Default.isAutoUvCPU)
                {
                    await DisableCpuUndervoltAsync();
                    return;
                }

                monitor ??= new InstabilityMonitor();

                cpuController ??= new AdaptiveUndervoltController(
                    monitor,
                    minOffset: -50,
                    stepSize: 1,
                    stableThreshold: 8,
                    cooldownThreshold: 4,
                    isIgpu: false,
                    minimumEvaluationIntervalMilliseconds: 1000,
                    idleEntrySamples: 3,
                    idleExitSamples: 2,
                    idleExitMarginPercent: 2f
                );

                int requestedOffset = cpuController.UpdateOffset();

                if (lastCPUUVOffset != requestedOffset)
                {
                    string commandValues = BuildCpuOffsetCommand(requestedOffset);
                    await RyzenAdj_To_UXTU.TranslateAsync(commandValues, false, true);
                    lastCPUUVOffset = requestedOffset;
                }

                if (cpuController.GetLastAppliedOffset() != requestedOffset)
                    cpuController.RecordAppliedOffset(requestedOffset);
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed CPU undervolt");
            }
        }

        private async Task ProcessIgpuUndervoltAsync()
        {
            try
            {
                if (!Family.IsZen || !Settings.Default.isAutoUviGPU)
                {
                    await DisableIgpuUndervoltAsync();
                    return;
                }

                monitor ??= new InstabilityMonitor();

                iGpuController ??= new AdaptiveUndervoltController(
                    monitor,
                    minOffset: -50,
                    stepSize: 1,
                    stableThreshold: 8,
                    cooldownThreshold: 4,
                    isIgpu: true,
                    minimumEvaluationIntervalMilliseconds: 1000
                );

                int requestedOffset = iGpuController.UpdateOffset();

                if (lastiGPUUVOffset != requestedOffset)
                {
                    string commandValues = BuildIgpuOffsetCommand(requestedOffset);
                    await RyzenAdj_To_UXTU.TranslateAsync(commandValues, false, true);
                    lastiGPUUVOffset = requestedOffset;
                }

                if (iGpuController.GetLastAppliedOffset() != requestedOffset)
                    iGpuController.RecordAppliedOffset(requestedOffset);
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed iGPU undervolt");
            }
        }

        private async Task DisableCpuUndervoltAsync()
        {
            try
            {
                int appliedOffset = cpuController?.GetLastAppliedOffset() ?? lastCPUUVOffset;

                if (appliedOffset != 0 || lastCPUUVOffset != 0)
                {
                    await RyzenAdj_To_UXTU.TranslateAsync(
                        BuildCpuOffsetCommand(0),
                        false,
                        true
                    );

                    lastCPUUVOffset = 0;
                    cpuController?.RecordAppliedOffset(0);
                }

                cpuController?.Dispose();
                cpuController = null;
            } catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed to disable CPU undervolt");
            }
        }

        private async Task DisableIgpuUndervoltAsync()
        {
            try
            {
                int appliedOffset = iGpuController?.GetLastAppliedOffset() ?? lastiGPUUVOffset;

                if (appliedOffset != 0 || lastiGPUUVOffset != 0)
                {
                    await RyzenAdj_To_UXTU.TranslateAsync(
                        BuildIgpuOffsetCommand(0),
                        false,
                        true
                    );

                    lastiGPUUVOffset = 0;
                    iGpuController?.RecordAppliedOffset(0);
                }

                iGpuController?.Dispose();
                iGpuController = null;
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed to disable iGPU undervolt");
            }
        }

        private string BuildCpuOffsetCommand(int offset)
        {
            if (Family.FAM < Family.RyzenFamily.Renoir)
                return $"--set-coper={offset & 0xFFFF} ";

            return $"--set-coall={EncodeCurveOptimiserOffset(offset)} ";
        }

        private static string BuildIgpuOffsetCommand(int offset)
        {
            return $"--set-cogfx={EncodeCurveOptimiserOffset(offset)} ";
        }

        private static uint EncodeCurveOptimiserOffset(int offset)
        {
            if (offset >= 0)
                return (uint)offset;

            long magnitude = -(long)offset;

            if (magnitude > 0x100000)
                throw new ArgumentOutOfRangeException(nameof(offset));

            return 0x100000u - (uint)magnitude;
        }

        private static ushort statuscode;

        public static void GetBatteryStatus()
        {
            try
            {
                using var batteryClass = new ManagementClass("Win32_Battery");
                using var batteries = batteryClass.GetInstances();

                foreach (ManagementObject battery in batteries)
                {
                    using (battery)
                        statuscode = (ushort)battery["BatteryStatus"];
                }
            }
            catch (Exception ex)
            {
                // Handle exceptions if necessary
                DiagnosticLogger.LogError(ex, "Failed to get battery status");
            }
        }

        private async Task ReapplyAsync()
        {
            try
            {

                if (_startupApplyPending || _automaticTuningSuppressed || !Settings.Default.AutoReapply || Settings.Default.isAdaptiveModeRunning)
                    return;

                string commands = GamePresetService.ReapplyCommands;
                if (!string.IsNullOrEmpty(commands))
                    await RyzenAdj_To_UXTU.ReapplySavedPresetAsync(commands);
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed during auto-reapply tick");
            }
        }

        static string lastAppliedState = "";
        private async Task ApplyPowerModeAsync(PowerModeChangedEventArgs e)
        {
            try
            {
                if (e.Mode == PowerModes.Resume) AppliedPowerLimits.Publish(AppliedPowerLimits.Empty);
                if (_automaticTuningSuppressed)
                    return;

                if ((bool)Settings.Default.isAdaptiveModeRunning == false)
                {
                    if (e.Mode == PowerModes.StatusChange)
                    {
                        if ((string.IsNullOrEmpty(Settings.Default.acCommandString) || Settings.Default.acPreset == "None") &&
                            (string.IsNullOrEmpty(Settings.Default.dcCommandString) || Settings.Default.dcPreset == "None"))
                            return;

                        await Task.Run(GetBatteryStatus);
                        await Task.Run(PremadePresets.SetPremadePresets);

                        if (statuscode == 2 || statuscode == 6 || statuscode == 7 || statuscode == 8)
                        {
                            if (Settings.Default.acCommandString != null && Settings.Default.acCommandString != "" && Settings.Default.acPreset != "None")
                            {
                                Settings.Default.acCommandString = PowerCommands(Settings.Default.acPreset, Settings.Default.acCommandString);

                                Settings.Default.CommandString = Settings.Default.acCommandString;
                                Settings.Default.Save();
                                await TranslatePresetAsync(Settings.Default.acCommandString, Settings.Default.acPreset);

                                if (lastAppliedState != "ac") ToastNotification.ShowToastNotification("Charge Preset Applied!", $"Your charge preset settings have been applied!");
                                lastAppliedState = "ac";
                            }
                        }
                        else
                        {
                            if (Settings.Default.dcCommandString != null && Settings.Default.dcCommandString != "" && Settings.Default.dcPreset != "None")
                            {
                                Settings.Default.dcCommandString = PowerCommands(Settings.Default.dcPreset, Settings.Default.dcCommandString);
                                Settings.Default.CommandString = Settings.Default.dcCommandString;
                                Settings.Default.Save();
                                await TranslatePresetAsync(Settings.Default.dcCommandString, Settings.Default.dcPreset);

                                if (lastAppliedState != "dc") ToastNotification.ShowToastNotification("Discharge Preset Applied!", $"Your discharge preset settings have been applied!");
                                lastAppliedState = "dc";
                            }
                        }
                    }

                    if (e.Mode == PowerModes.Resume)
                    {
                        var preset = Settings.Default.resumePreset;
                        var commands = _presets.GetCommands(preset);
                        if (!string.IsNullOrWhiteSpace(commands))
                        {
                            Settings.Default.premadePreset = PresetCatalogService.PremadeIndex(preset);
                            Settings.Default.resumeCommandString = commands;
                            Settings.Default.CommandString = commands;
                            Settings.Default.Save();
                            await TranslatePresetAsync(commands, preset);

                            if (lastAppliedState != "resume") ToastNotification.ShowToastNotification("Resume Preset Applied!", $"Your resume preset settings have been applied!");
                            lastAppliedState = "resume";
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DiagnosticLogger.LogError(ex, "Failed during power mode change handling");
            }
        }


        private static string PowerCommands(string? name, string commands)
        {
            var index = PresetCatalogService.PremadeIndex(name);
            Settings.Default.premadePreset = index;
            return index switch
            {
                0 => PremadePresets.EcoPreset,
                1 => PremadePresets.BalPreset,
                2 => PremadePresets.PerformancePreset,
                3 => PremadePresets.ExtremePreset,
                _ => commands
            };
        }

        private static Task TranslatePresetAsync(string commands, string? configuredName)
        {
            var name = string.IsNullOrWhiteSpace(configuredName) || configuredName.Equals("None", StringComparison.OrdinalIgnoreCase)
                ? null : configuredName;
            bool premade = PresetCatalogService.PremadeIndex(name) >= 0;
            return RyzenAdj_To_UXTU.TranslateAsync(commands, appliedName: premade ? name![5..] : name, localizeAppliedName: premade);
        }


}
