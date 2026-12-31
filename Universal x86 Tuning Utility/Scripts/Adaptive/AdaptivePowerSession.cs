using System;
using System.Collections.Generic;
using System.Numerics;
using Universal_x86_Tuning_Utility.Scripts.AMD_Backend;
using Universal_x86_Tuning_Utility.Services;
using Universal_x86_Tuning_Utility.Services.Performance;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal readonly record struct AdaptivePowerSettings(int Target, int Minimum, int Maximum, int Temperature,
    int Step, bool OnAc, string Gpu)
{
    internal bool AdaptiveClock { get; init; } = false;

    internal static AdaptivePowerSettings From(IAdaptiveControlState state, AdaptiveReadings readings)
    {
        int maximum = Family.IsSmu8 ? Math.Clamp((int)state.PowerLimit, 5, Smu8Commands.MaximumPower)
            : Math.Clamp((int)state.PowerLimit, 8, 300);
        int minimum = Math.Clamp((int)state.MinPowerLimit, 5, maximum);
        return new(Math.Clamp((int)state.TargetFps, 10, 360), minimum * 1000, maximum * 1000,
            Math.Clamp((int)state.Temp, 10, Family.IsSmu8 ? Smu8Commands.MaximumTemperature : 105),
            Family.TYPE == Family.ProcessorType.Intel ? 1000 : 500,
            readings.OnAc, readings.GpuName)
        {
            AdaptiveClock = Family.IsZen && Family.TYPE == Family.ProcessorType.Amd_Apu &&
                state.IsGpuFpsBased && state.IsTBOiGPUEnabled
        };
    }

    internal int Round(double power) => Math.Clamp((int)Math.Round(power / Step, MidpointRounding.AwayFromZero) * Step, Minimum, Maximum);

    internal string Command(int power) => Family.TYPE switch
    {
        _ when !Family.SupportsPowerLimits => "",
        _ when Family.IsSmu8 => Smu8Commands.PowerLimits(Temperature, power),
        Family.ProcessorType.Amd_Apu => $"--tctl-temp={Temperature} --cHTC-temp={Temperature} " +
            $"--stapm-limit={power} --fast-limit={power} --slow-limit={power} ",
        Family.ProcessorType.Amd_Desktop_Cpu => $"--tctl-temp={Temperature} --ppt-limit={power} ",
        Family.ProcessorType.Intel => $"--intel-pl={power / 1000} ",
        _ => ""
    };
}

internal sealed class AdaptivePowerSession
{
    private static readonly HashSet<string> BackgroundProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "ShellExperienceHost", "StartMenuExperienceHost", "SearchHost",
        "msedge", "chrome", "firefox", "msedgewebview2", "steamwebhelper", "steam"
    };

    private static readonly HashSet<string> Overlays = new(StringComparer.OrdinalIgnoreCase)
    {
        "GameBar", "GameBarFTServer", "UXTU.Gamebar", "UXTU.Gamebar.Bridge", "GameOverlayUI", "Discord", "DiscordCanary", "NVIDIA Overlay"
    };

    private readonly AdaptivePowerMemory memory;
    private AdaptivePowerController? controller;
    private AdaptivePerformanceTarget target = new();
    private AdaptivePowerSettings settings;
    private FpsMetricsSnapshot? lastSample;
    private string executable = "";
    private int processId, power;
    private double started, effective, lastUpdate, lastFrame = double.NegativeInfinity, lastOverlay = double.NegativeInfinity;
    private double previousShortfall;
    private uint deficits;
    private PowerConditions? trial;

    internal AdaptivePowerSession(string path) => memory = new AdaptivePowerMemory(path);

    internal int RequestedMilliwatts => power;
    internal bool PowerTrialActive => controller?.PowerTrialActive == true || target.CheckPower.HasValue;

    internal bool SaveDue => memory.SaveDue;

    internal void Save() => memory.Flush();

    internal static bool HasFrames(FpsMetricsSnapshot frame, FpsMetricsSnapshot? previous = null)
    {
        if (!frame.IsAvailable || frame.Fps <= 0 || frame.ProcessId <= 0 || frame.ProcessId == Environment.ProcessId)
            return false;
        if (previous != null && ReferenceEquals(frame.ProcessName, previous.ProcessName)) return true;
        return !string.IsNullOrWhiteSpace(frame.ProcessName) && !BackgroundProcesses.Contains(frame.ProcessName) &&
            !Overlays.Contains(frame.ProcessName);
    }

    private void Begin(AdaptivePowerSettings options, int pid, string app, int? applied, bool cool, double now)
    {
        bool sameGame = pid == processId && app == executable && power > 0;
        settings = options;
        processId = pid;
        executable = app;
        started = now;
        effective = options.Target;
        deficits = 0;
        previousShortfall = 0;
        trial = null;
        target = new AdaptivePerformanceTarget();
        double startTime = !cool && lastUpdate > 0 ? Math.Min(lastUpdate, now) : now;
        controller = new AdaptivePowerController(options.Minimum, options.Maximum, options.Temperature, options.Step, startTime);
        string key = pid == 0 ? "" : AdaptivePowerMemory.Key(app,
            FormattableString.Invariant($"{Family.TYPE}|{Family.CPUName}|{options.Gpu}|{options.OnAc}|{options.Target}|{options.Minimum}|{options.Maximum}|{options.Temperature}") +
            (options.AdaptiveClock ? "|TBO" : ""));
        var saved = memory.Select(key, options.Minimum, options.Maximum);
        controller.RecallLearning(saved.Model);
        int current = options.Round(applied ?? (power > 0 ? power : options.Minimum));
        power = pid == 0 || sameGame ? current : options.Round(saved.Power);
        if (!cool) power = Math.Min(current, power);
    }

    internal int Update(AdaptivePowerSettings options, AdaptiveReadings readings, FpsMetricsSnapshot frame,
        int? applied, long timestamp, bool clockSettling = false)
    {
        double now = timestamp / 1000d;
        long age = timestamp - readings.SampledAt;
        bool fresh = age is >= 0 and <= 2500;
        double cpu = fresh && readings.HasCpuSample ? readings.CpuTemperature : double.NaN;
        double gpu = fresh && readings.GpuTemperature > 0 ? readings.GpuTemperature : double.NaN;
        double hottest = Math.Max(double.IsFinite(cpu) ? cpu : 0, double.IsFinite(gpu) ? gpu : 0);
        bool cool = double.IsFinite(cpu) && hottest <= options.Temperature - 5;
        bool valid = !ReferenceEquals(frame, lastSample) && HasFrames(frame, lastSample) && (frame.LastPresentMs <= 0 ||
            lastSample?.ProcessId != frame.ProcessId || frame.LastPresentMs > lastSample.LastPresentMs);
        int pid = processId;
        string app = executable;
        double fps = double.NaN;
        if (valid)
        {
            lastSample = frame;
            pid = frame.ProcessId;
            app = string.IsNullOrEmpty(frame.ExecutablePath) ? frame.ProcessName : frame.ExecutablePath;
            fps = frame.FrameTimeMs is > 0 and < 1000 ? 1000 / frame.FrameTimeMs : frame.Fps;
            if (now - lastFrame > 1.5) deficits = 0;
            lastFrame = now;
            lastOverlay = double.NegativeInfinity;
        }
        else if (pid != 0)
        {
            bool overlay = frame.IsAvailable && Overlays.Contains(frame.ProcessName);
            if (overlay)
            {
                if (lastOverlay < lastFrame) controller?.BreakSurplus();
                lastOverlay = now;
            }
            bool closingOverlay = !frame.IsAvailable && now - lastOverlay <= 1;
            if (now - lastFrame > 10 || now - lastFrame > 1.5 && !overlay && !closingOverlay)
            {
                pid = 0;
                app = "";
            }
        }

        int activeLimit = applied is > 0 ? applied.Value : power;
        if (power > 0) activeLimit = Math.Min(activeLimit, power);
        if (!double.IsFinite(cpu) || !cool && activeLimit > 0 && activeLimit < options.Minimum)
        {
            power = activeLimit > 0
                ? Math.Clamp(activeLimit / options.Step * options.Step, 5000, options.Minimum)
                : options.Minimum;
            controller = null;
            lastUpdate = now;
            return power;
        }
        double elapsed = now - lastUpdate;
        if (controller == null || options != settings || processId != pid || app != executable || elapsed < 0)
            Begin(options, pid, app, applied, cool, now);
        lastUpdate = now;
        if (!cool && applied is > 0 && applied < power)
            power = Math.Max(options.Minimum, applied.Value / options.Step * options.Step);
        if (!valid && pid != 0 && hottest < options.Temperature)
        {
            previousShortfall = 0;
            return power;
        }

        bool confirmed = applied == power;
        bool stable = confirmed && now - started >= 2;
        var control = controller!;
        bool testing = control.PowerTrialActive;
        if (valid && cool && (!confirmed && (testing || target.IsLimited) || confirmed && clockSettling && !testing))
        {
            target.WaitForPower(now);
            control.WaitForPower(now);
            memory.Observe(now, power, false, control);
            previousShortfall = 0;
            deficits = 0;
            return power;
        }
        double recent = valid && frame.RecentFrameTimeMs is > 0 and < 1000 ? 1000 / frame.RecentFrameTimeMs : double.NaN;
        bool recovered = valid && fps < effective * .99 && recent > fps && frame.UninterruptedFrameTimeMs > 0;
        if (recovered)
        {
            double pace = Math.Min(recent, 1000 / frame.UninterruptedFrameTimeMs);
            fps = Math.Max(fps, Math.Min(effective, pace));
        }
        var conditions = new PowerConditions(readings.CpuLoad, readings.GpuUsage, hottest, power)
        {
            FrameRate = valid ? fps : 0
        };
        double nextTarget = target.Update(options.Target, conditions, now, stable && cool, power == options.Maximum, testing);
        if (effective != nextTarget || target.CheckPower.HasValue)
        {
            deficits = 0;
            previousShortfall = 0;
            effective = nextTarget;
            if (target.CheckPower is int check)
            {
                memory.Observe(now, power, false, control);
                power = options.Round(check);
                return power;
            }
        }
        double margin = Math.Max(.5, effective * .01);
        if (options.AdaptiveClock) margin = Math.Min(margin, effective * .02);
        bool belowTarget = valid && fps < effective - margin;
        if (valid) deficits = ((deficits << 1) | (belowTarget ? 1u : 0u)) & 31;
        bool shortfall = confirmed && cool && belowTarget && fps < effective * .98 &&
            (readings.CpuLoad is >= 75 and <= 100 || readings.GpuUsage is >= 90 and <= 100) &&
            !target.IsLimited && !testing &&
            (double.IsFinite(recent) ? recent < effective * .98 : elapsed >= .45);
        bool fallingBehind = shortfall && previousShortfall > 0 && elapsed is > 0 and <= .75 &&
            (fps < effective * .92 || fps < previousShortfall - effective * .01);
        bool sustained = belowTarget && (BitOperations.PopCount(deficits) >= 3 || fallingBehind);
        previousShortfall = shortfall ? fps : 0;
        bool allowRise = confirmed && (!belowTarget || sustained);
        bool smooth = frame.OnePercentFrameTimeMs <= 1000 / (effective * .8);
        bool changedScene = belowTarget && trial is { } prior && conditions.LoadIncreased(prior.Cpu, prior.Gpu);
        bool allowTrial = target.CanProbe && smooth && !recovered && !changedScene &&
            (testing || power > options.Minimum && conditions.Cpu < 75 && conditions.Gpu < 90 &&
                (!double.IsFinite(recent) || recent >= effective * .98) &&
                memory.AllowTrial(conditions));
        bool lightScene = conditions.HasSpareCapacity && (fps > options.Target * 1.25 ||
            fps < options.Target * .8 || power == options.Minimum && fps >= options.Target * .98);
        bool learn = !recovered && !lightScene && effective == options.Target;
        var next = control.AdjustPowerLimit(now, conditions, age <= 1250 ? readings.CpuPower : 0, recent, effective, margin, pid != 0,
            stable, confirmed, allowRise, allowTrial, target.IsLimited, sustained, learn);

        if (control.PowerTrialFailed && trial is { } failed) memory.FailedTrial(failed);
        if (!control.PowerTrialActive) trial = null;
        else trial ??= conditions;
        memory.Observe(now, power, learn && stable && cool && valid && !testing && !control.PowerTrialActive, control);
        power = options.Round(next);
        return power;
    }
}
