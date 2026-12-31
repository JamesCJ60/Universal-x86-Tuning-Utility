using System;
using System.IO;
using System.Threading.Tasks;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.Adaptive;
using Universal_x86_Tuning_Utility.Services.Performance;

namespace Universal_x86_Tuning_Utility.Services;

public interface IAdaptiveControlState : ISuperResolutionState
{
    int WindowsBoostModeIndex { get; }
    bool IsWindowsMinStateEnabled { get; }
    double WindowsMinState { get; }
    bool IsWindowsMaxStateEnabled { get; }
    double WindowsMaxState { get; }
    bool IsWindowsMaxFrequencyEnabled { get; }
    double WindowsMaxFrequency { get; }
    bool IsWindowsEppEnabled { get; }
    double WindowsEpp { get; }
    bool IsWindowsCoreParkingEnabled { get; }
    double WindowsCoreParking { get; }
    bool IsWindowsMaxUnparkedCoresEnabled { get; }
    double WindowsMaxUnparkedCores { get; }
    double MinCpuClk { get; }
    double Temp { get; }
    double PowerLimit { get; }
    double MinPowerLimit { get; }
    bool IsFpsBased { get; }
    double TargetFps { get; }
    double Polling { get; }
    bool IsCurveEnabled { get; }
    double Curve { get; }
    bool IsTBOiGPUEnabled { get; }
    bool IsGpuFpsBased { get; }
    double MaxGfxClk { get; }
    double MinGfxClk { get; }
    bool IsRadeonGraphEnabled { get; }
    bool IsAntiLagEnabled { get; }
    bool IsRSREnabled { get; }
    double RSR { get; }
    bool IsBoostEnabled { get; }
    double Boost { get; }
    bool IsImageSharpEnabled { get; }
    double ImageSharp { get; }
    bool IsSyncEnabled { get; }
    bool IsNVEnabled { get; }
    double NVMaxCore { get; }
    double NVCore { get; }
    double NVMem { get; }
    int AsusPowerIndex { get; }
}

public interface IAdaptiveControlService
{
    void Reset();
    Task UpdateAsync(IAdaptiveControlState state, AdaptiveReadings readings, bool isAsus);
}

public sealed class AdaptiveControlService : IAdaptiveControlService, IDisposable
{
    private readonly IPresetApplicationService _application;
    private readonly IFpsMonitoringService _fps;
    private IDisposable? _fpsLease;
    private AdaptivePowerSession? _power;
    private AdaptiveGpuSession? _gpu;
    private readonly CPUControl _cpu = new();
    private iGPUControl? _loadGpu;
    private long _nextSettings, _nextCorrection;
    private (Family.ProcessorType Processor, int Power, int Temperature) _commandKey;
    private string _powerCommand = "";

    private string lastCPU = "", lastCO = "", lastiGPU = "";
    public AdaptiveControlService(IPresetApplicationService application, IFpsMonitoringService fps)
    {
        _application = application;
        _fps = fps;
    }

    public void Reset()
    {
        _cpu.Reset(AppliedMilliwatts ?? (_power is { RequestedMilliwatts: > 0 } ? _power.RequestedMilliwatts : null));
        _loadGpu = null;
        _fpsLease?.Dispose();
        _fpsLease = null;
        _power?.Save();
        _power = null;
        _gpu?.Save();
        _gpu = null;
        _nextSettings = _nextCorrection = 0;
        lastCPU = lastCO = lastiGPU = "";
    }

    public void Dispose() => Reset();

    private static (bool Power, bool Gpu) Tracking(IAdaptiveControlState state)
    {
        if (!Family.SupportsPowerLimits || !double.IsFinite(state.TargetFps) || state.TargetFps <= 0) return default;
        return (state.IsFpsBased, Family.IsZen && Family.TYPE == Family.ProcessorType.Amd_Apu && state.IsTBOiGPUEnabled && state.IsGpuFpsBased);
    }

    private static string HistoryPath(string name) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UXTU", "Adaptive", name);

    private static int? AppliedMilliwatts => AppliedPowerLimits.Current.CpuWatts is > 0 and var watts
        ? (int)Math.Round(watts * 1000) : null;

    public async Task UpdateAsync(IAdaptiveControlState state, AdaptiveReadings readings, bool isAsus)
    {
        try
        {
            if (readings == null) return;
            var (fpsPower, fpsGpu) = Tracking(state);
            if (_fpsLease != null && (fpsPower != (_power != null) || fpsGpu != (_gpu != null))) Reset();
            bool tracking = fpsPower || fpsGpu;
            if (tracking)
            {
                _fpsLease ??= _fps.Acquire();
                if (fpsPower) _power ??= await Task.Run(static () => new AdaptivePowerSession(HistoryPath("power.json")));
                if (fpsGpu) _gpu ??= await Task.Run(static () => new AdaptiveGpuSession(HistoryPath("gpu.json")));
                if (_power?.SaveDue == true) await Task.Run(_power.Save);
                if (_gpu?.SaveDue == true) await Task.Run(_gpu.Save);
                if (Tracking(state) != (fpsPower, fpsGpu)) return;
            }

            long now = Environment.TickCount64;
            bool settingsDue = !tracking || now >= _nextSettings;
            var frame = tracking ? _fps.Latest : FpsMetricsSnapshot.Empty;
            if (!frame.IsRecent) frame = FpsMetricsSnapshot.Empty;
            var options = AdaptivePowerSettings.From(state, readings);
            double polling = double.IsFinite(state.Polling) ? Math.Clamp(state.Polling, .1, 8) : 2;
            long age = now - readings.SampledAt;
            bool fresh = age >= 0 && age <= (tracking ? 2500 : Math.Max(2500, polling * 1500));
            int temperature = fresh && readings.HasCpuSample
                ? Math.Max(readings.CpuTemperature, readings.GpuTemperature) : 0;
            int? applied = AppliedMilliwatts;
            string cpuCommand = lastCPU, gpuCommand = lastiGPU;
            if (_gpu != null)
            {
                bool powerChanging = _power != null && (_power.PowerTrialActive || _power.RequestedMilliwatts != applied);
                gpuCommand = _gpu.Update(AdaptiveGpuSettings.From(state, options), readings, frame, applied, powerChanging, now);
            }
            if (_power != null || settingsDue && Family.SupportsPowerLimits)
            {
                int power = _power?.Update(options, readings, frame, applied, now, _gpu?.WaitForClock(now) == true)
                    ?? _cpu.UpdatePowerLimit(options, temperature, readings.CpuLoad, applied);
                var key = (Family.TYPE, power, options.Temperature);
                if (_commandKey != key)
                {
                    _commandKey = key;
                    _powerCommand = options.Command(power);
                }
                cpuCommand = _powerCommand;
                bool aboveLimit = applied > options.Maximum || applied > power &&
                    Math.Max(readings.CpuTemperature, readings.GpuTemperature) >= options.Temperature;
                if (!aboveLimit) _nextCorrection = 0;
                else if (now >= _nextCorrection)
                {
                    _nextCorrection = now + 1000;
                    lastCPU = "";
                }
                if (settingsDue && power != applied) lastCPU = "";
            }

            if (!settingsDue)
            {
                string changes = (cpuCommand != lastCPU ? cpuCommand : "") + (gpuCommand != lastiGPU ? gpuCommand : "");
                if (changes.Length > 0) await _application.ApplyAsync(changes, isAutoReapply: true);
                lastCPU = cpuCommand;
                lastiGPU = gpuCommand;
                return;
            }
            if (tracking) _nextSettings = now + (long)(polling * 1000);
            bool tuneCurve = Family.UsesSmu && state.IsCurveEnabled && temperature > 0;

            if (!fpsGpu)
            {
                bool tuneGpu = Family.IsZen && Family.TYPE == Family.ProcessorType.Amd_Apu &&
                    state.IsTBOiGPUEnabled && !state.IsGpuFpsBased;
                if (tuneGpu) _loadGpu ??= new iGPUControl();
                else _loadGpu = null;
                gpuCommand = _loadGpu?.Update(AdaptiveGpuSettings.From(state, options), readings, temperature) ?? "";
            }

            var boostMode = state.WindowsBoostModeIndex > 0 ? state.WindowsBoostModeIndex - 1 : -1;
            var minState = state.IsWindowsMinStateEnabled ? (int)state.WindowsMinState : -1;
            var maxState = state.IsWindowsMaxStateEnabled ? (int)state.WindowsMaxState : -1;
            var frequency = state.IsWindowsMaxFrequencyEnabled ? (int)state.WindowsMaxFrequency : -1;
            var epp = state.IsWindowsEppEnabled ? (int)state.WindowsEpp : -1;
            var parking = state.IsWindowsCoreParkingEnabled ? (int)state.WindowsCoreParking : -1;
            var unparked = state.IsWindowsMaxUnparkedCoresEnabled ? (int)state.WindowsMaxUnparkedCores : -1;
            string commandString = boostMode >= 0 || minState >= 0 || maxState >= 0 || frequency >= 0 || epp >= 0 || parking >= 0 || unparked >= 0
                ? $"--Win-CPU={boostMode},{maxState},{frequency},{epp},{minState},{parking},{unparked} " : "";

            commandString += state.SuperResolution.BuildCommand(state);

            if (isAsus)
            {
                if (state.AsusPowerIndex > 0) commandString = commandString + $"--ASUS-Power={state.AsusPowerIndex} ";
            }

            if (cpuCommand != lastCPU) commandString += cpuCommand;

            var curveCommand = tuneCurve ? _cpu.CurveOptimiserLimit(readings.CpuLoad, (int)state.Curve) : "";
            if (curveCommand != lastCO) commandString += curveCommand;
            if (gpuCommand != lastiGPU) commandString += gpuCommand;

            if (state.IsRadeonGraphEnabled == true)
            {
                if (state.IsAntiLagEnabled == true) commandString = commandString + $"--ADLX-Lag=0-true --ADLX-Lag=1-true ";
                else commandString = commandString + $"--ADLX-Lag=0-false --ADLX-Lag=1-false ";

                if (state.IsRSREnabled == true) commandString = commandString + $"--ADLX-RSR=true-{(int)state.RSR} ";
                else commandString = commandString + $"--ADLX-RSR=false-{(int)state.RSR} ";

                if (state.IsBoostEnabled == true) commandString = commandString + $"--ADLX-Boost=0-true-{(int)state.Boost} --ADLX-Boost=1-true-{(int)state.Boost} ";
                else commandString = commandString + $"--ADLX-Boost=0-false-{(int)state.Boost} --ADLX-Boost=1-false-{(int)state.Boost} ";

                if (state.IsImageSharpEnabled == true) commandString = commandString + $"--ADLX-ImageSharp=0-true-{(int)state.ImageSharp} --ADLX-ImageSharp=1-true-{(int)state.ImageSharp} ";
                else commandString = commandString + $"--ADLX-ImageSharp=0-false-{(int)state.ImageSharp} --ADLX-ImageSharp=1-false-{(int)state.ImageSharp} ";

                if (state.IsSyncEnabled == true) commandString = commandString + $"--ADLX-Sync=0-true --ADLX-Sync=1-true ";
                else commandString = commandString + $"--ADLX-Sync=0-false --ADLX-Sync=1-false ";
            }

            if (state.IsNVEnabled == true)
                commandString += FormattableString.Invariant($"--NVIDIA-Clocks={state.NVMaxCore}-{state.NVCore}-{state.NVMem} ");

            await _application.ApplyAsync(commandString, isAutoReapply: true);
            lastCPU = cpuCommand;
            lastCO = curveCommand;
            lastiGPU = gpuCommand;
        }
        catch (Exception ex) { Serilog.Log.Error(ex, "Failed to apply adaptive settings"); }
    }
}
