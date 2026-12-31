using System;
using Universal_x86_Tuning_Utility.Services;
using Universal_x86_Tuning_Utility.Services.Performance;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal readonly record struct AdaptiveGpuSettings(AdaptivePowerSettings Power, int Minimum, int Maximum,
    int CpuFloor, bool FpsPower)
{
    internal static AdaptiveGpuSettings From(IAdaptiveControlState state, AdaptivePowerSettings power) =>
        new(power, (int)state.MinGfxClk, (int)state.MaxGfxClk, (int)state.MinCpuClk, state.IsFpsBased);

    internal bool Valid => Minimum >= 200 && Maximum <= 3400 && Minimum <= Maximum &&
        CpuFloor is >= 0 and <= 4000 && Power.Target is >= 10 and <= 360;

    internal string Key(string app) => AdaptivePowerMemory.Key(app, FormattableString.Invariant(
        $"{Family.CPUName}|{Power.Gpu}|{Power.OnAc}|{Power.Target}|{Power.Temperature}|{FpsPower}|{Power.Minimum}|{Power.Maximum}|{Minimum}|{Maximum}|{CpuFloor}"));
}

internal sealed class AdaptiveGpuSession
{
    private readonly record struct Sample(int Clock, double Fps, int Load, int CpuLoad, int Temperature);
    private readonly AdaptiveGpuLearning learning;
    private AdaptiveGpuSettings settings;
    private FpsMetricsSnapshot? lastFrame;
    private Sample? baseline;
    private int? power;
    private int requested, failedClock;
    private double limitedFps;
    private long lastSensor = -1, lastGame, changedAt, powerChangedAt, retryAt, holdPowerUntil, protectUntil;
    private long? deficitSince, spareSince, onTargetSince, constrainedSince;
    private int referenceClock, referenceSamples, boostSamples;
    private double referenceFps, boostedFps;
    private long lastDeficit;
    private string command = "";

    internal AdaptiveGpuSession(string path) => learning = new AdaptiveGpuLearning(path);
    internal bool SaveDue => learning.SaveDue;
    internal void Save() => learning.Save();
    internal bool WaitForClock(long now) => now < holdPowerUntil || Settling(now) ||
        baseline.HasValue && now - changedAt is >= 0 and < 1500;
    private bool Settling(long now) => requested > 0 && now - changedAt is >= 0 and < 750;

    private void ClearSamples()
    {
        deficitSince = spareSince = onTargetSince = constrainedSince = null;
        holdPowerUntil = 0;
        baseline = null;
    }

    private void ResetClock()
    {
        lastFrame = null;
        lastSensor = -1;
        requested = failedClock = 0;
        command = "";
        ClearSamples();
    }

    private string Request(int clock, long now, Sample? before = null)
    {
        clock = Math.Clamp(clock, settings.Minimum, settings.Maximum);
        if (clock != requested)
        {
            ClearSamples();
            if (before == null || clock < requested) failedClock = 0;
            requested = clock;
            changedAt = now;
            baseline = before;
            command = $"--gfx-clk={clock} ";
        }
        return command;
    }

    internal string Update(AdaptiveGpuSettings options, AdaptiveReadings readings, FpsMetricsSnapshot frame,
        int? applied, bool powerChanging, long timestamp)
    {
        if (!options.Valid || !readings.IncludesGpuTuning || timestamp - readings.SampledAt is < 0 or > 1250 ||
            !readings.HasCpuSample || readings.GpuClock is <= 0 or > 5000 || readings.GpuLoad is < 0 or > 100)
        {
            ResetClock();
            return "";
        }

        if (settings != options || timestamp < lastSensor)
        {
            settings = options;
            ResetClock();
        }
        if (powerChanging || power != applied)
        {
            if (powerChanging || !applied.HasValue || applied < power)
            {
                failedClock = 0;
                baseline = null;
            }
            power = applied;
            powerChangedAt = timestamp;
        }
        if (readings.SampledAt <= lastSensor) return command;
        holdPowerUntil = 0;
        long elapsed = readings.SampledAt - lastSensor;
        lastSensor = readings.SampledAt;
        if (elapsed > 1250) ClearSamples();

        int temperature = Math.Max(readings.CpuTemperature, readings.GpuTemperature);
        int clock = readings.GpuClock;
        int load = readings.GpuLoad;
        int limit = options.Power.Temperature;
        int current = requested > 0 ? Math.Min(requested, clock) : clock;
        if (temperature >= limit)
        {
            ClearSamples();
            if (requested == 0 && current <= options.Minimum) return "";
            if (requested == 0 || timestamp - changedAt >= 500)
                return Request(current - (temperature >= limit + 3 ? 200 : 100), timestamp);
            return command;
        }
        if (!AdaptivePowerSession.HasFrames(frame) || ReferenceEquals(lastFrame, frame) ||
            lastFrame?.ProcessId == frame.ProcessId && frame.LastPresentMs > 0 && frame.LastPresentMs <= lastFrame.LastPresentMs)
        {
            if (timestamp - lastGame > 1500) ClearSamples();
            if (!frame.IsAvailable && timestamp - lastGame > 3000 && requested > 0 && load < 20 && timestamp - changedAt >= 1000)
                return Request(current - 100, timestamp);
            return command;
        }

        if (frame.ProcessId != lastFrame?.ProcessId || frame.ExecutablePath != lastFrame.ExecutablePath ||
            frame.ProcessName != lastFrame.ProcessName || timestamp - lastGame > 1500)
        {
            string app = string.IsNullOrEmpty(frame.ExecutablePath) ? frame.ProcessName : frame.ExecutablePath;
            learning.Select(options.Key(app));
            ClearSamples();
            protectUntil = retryAt = failedClock = referenceClock = 0;
        }
        lastFrame = frame;
        lastGame = timestamp;
        if (clock > options.Maximum) return Request(options.Maximum, timestamp);
        if (readings.CpuClock <= 0 || readings.GpuMemoryClock <= 0 || temperature > limit - 5 || powerChanging)
        {
            ClearSamples();
            return command;
        }
        if (readings.CpuClock <= options.CpuFloor || readings.GpuMemoryClock < 550)
        {
            deficitSince = spareSince = onTargetSince = null;
            baseline = null;
            constrainedSince ??= lastSensor;
            if (lastSensor - constrainedSince >= 1000 && current > options.Minimum)
                return Request(current - 50, timestamp);
            return command;
        }
        constrainedSince = null;
        if (clock < options.Minimum) return Request(options.Minimum, timestamp);
        if (Settling(timestamp) || requested > 0 && lastSensor <= changedAt) return command;

        double fps = frame.FrameTimeMs is > 0 and < 1000 ? 1000 / frame.FrameTimeMs : frame.Fps;
        double recent = frame.RecentFrameTimeMs is > 0 and < 1000 ? 1000 / frame.RecentFrameTimeMs : fps;
        if (fps is <= 0 or > 10000 || recent is <= 0 or > 10000)
        {
            ClearSamples();
            return command;
        }
        return Adjust(new Sample(clock, fps, load, readings.CpuLoad, temperature), recent,
            frame.OnePercentFrameTimeMs, readings.CpuPower, timestamp);
    }

    private string Adjust(Sample sample, double recent, double lowFrameTime, int packageWatts, long timestamp)
    {
        int clock = sample.Clock, load = sample.Load;
        double fps = sample.Fps;
        double target = settings.Power.Target;
        bool steady = Math.Abs(recent - fps) <= fps * .06;
        bool responding = false;
        bool spareConfirmed = false;
        if (baseline is { } before)
        {
            if (timestamp - changedAt < 1500 && Math.Abs(clock - before.Clock) < Math.Abs(requested - before.Clock) * .5)
                return command;
            baseline = null;
            if (steady && timestamp - changedAt <= 2000 && Comparable(before, sample))
            {
                double change = (clock - before.Clock) / (double)before.Clock;
                double gain = (fps - before.Fps) / before.Fps;
                bool isolated = changedAt - powerChangedAt >= 750;
                if (isolated && Math.Abs(fps - target) > target * .01)
                    learning.ObserveResponse(change, gain);
                if (change < 0 && before.Fps >= target * .99 && Math.Max(fps, recent) < target * .98)
                {
                    protectUntil = timestamp + 45000;
                    return Request(before.Clock, timestamp);
                }
                if (change > 0 && gain < change * .15 && fps < target * .98)
                {
                    if (failedClock > 0 && failedClock < before.Clock || before.Load < 88 && isolated && gain == 0)
                    {
                        int restore = failedClock > 0 ? Math.Min(failedClock, before.Clock) : before.Clock;
                        return RestoreClock(restore, fps, timestamp);
                    }
                    failedClock = before.Clock;
                }
                else
                {
                    failedClock = 0;
                    responding = isolated && change > .025 && gain >= change * .3 && gain <= change * 2;
                    spareConfirmed = isolated && change < 0 && gain >= -.005 && fps >= target * .99;
                    if (responding) protectUntil = timestamp + 20000;
                }
            }
            else failedClock = 0;
        }
        double pace = (fps + recent) * .5;
        if (Math.Abs(pace - limitedFps) > limitedFps * .18) retryAt = 0;
        bool busy = load >= 88;
        bool cpuHeadroom = sample.CpuLoad is >= 0 and < 90;
        bool belowTarget = Math.Max(fps, recent) < target * .98;
        bool shortfall = (busy || cpuHeadroom && load > 0) && belowTarget;
        bool smooth = lowFrameTime <= 1000 / (target * .8);
        bool surplus = Math.Min(fps, recent) > target * 1.06;
        bool headroom = load < 75 && Math.Min(fps, recent) >= target * .99 && timestamp >= protectUntil;
        bool cpuPressure = sample.CpuLoad is >= 90 and <= 100 && load < 55;
        bool spareCapacity = cpuPressure || smooth && (surplus || headroom);
        bool stablePower = timestamp - powerChangedAt >= 750;
        if (belowTarget && Math.Abs(fps - recent) < pace * .2 && load > 0 &&
            BoostIneffective(clock, pace, timestamp) && stablePower)
            return RestoreClock(referenceClock, pace, timestamp, Math.Abs(boostedFps - referenceFps) > .005 * referenceFps);
        deficitSince = shortfall ? deficitSince ?? (responding ? changedAt : lastSensor) : null;
        if (!shortfall) failedClock = 0;
        spareSince = spareCapacity && steady && stablePower ? spareSince ?? (spareConfirmed ? changedAt : lastSensor) : null;
        bool atTarget = stablePower && steady && smooth && (load >= 75 || timestamp < protectUntil) &&
            Math.Abs(fps - target) <= target * .02;
        onTargetSince = atTarget ? onTargetSince ?? lastSensor : null;
        if (lastSensor - onTargetSince >= 2000)
        {
            learning.ObserveTarget(clock);
            if (timestamp < protectUntil) protectUntil = Math.Max(protectUntil, timestamp + 20000);
            onTargetSince = lastSensor;
        }
        bool reached = requested == 0 || Math.Abs(clock - requested) <= Math.Max(50, requested * .05);
        if (!reached && timestamp - changedAt < 3000) return command;
        if (shortfall && reached && clock < settings.Maximum && timestamp >= retryAt && lastSensor - deficitSince < 1750 &&
            packageWatts is > 0 and <= 300 && packageWatts * 1000 + 1500 <= power)
            holdPowerUntil = timestamp + 1100;
        if (lastSensor - deficitSince >= 1000 && timestamp >= retryAt && (stablePower || !settings.FpsPower))
        {
            if (referenceClock != 0 && clock >= referenceClock + 225 &&
                boostSamples < 4 && boostedFps < referenceFps * 1.055 && timestamp - changedAt < 4000)
                return command;
            int estimate = learning.EstimateClock(clock, target / Math.Max(fps, recent));
            int maximumStep = busy || responding ? 150 : 100;
            int step = Math.Clamp((int)Math.Round((estimate - clock) / 25d) * 25, 25, maximumStep);
            return Request(clock + step, timestamp, steady ? sample : null);
        }
        bool plenty = load < 65 || Math.Min(fps, recent) > target * 1.25;
        if (lastSensor - spareSince >= (plenty ? 1250 : 2250) && clock > settings.Minimum)
        {
            int estimate = learning.EstimateClock(clock, target / Math.Min(fps, recent));
            int step = surplus ? Math.Clamp((int)Math.Round((clock - estimate) / 50d) * 25, 25, 150) :
                Math.Clamp((int)Math.Round(clock * (85 - load) / 2500d) * 25, 25, 150);
            return Request(clock - step, timestamp, surplus || headroom ? sample : null);
        }
        return command;
    }

    private bool BoostIneffective(int clock, double pace, long timestamp)
    {
        if (referenceClock == 0 || timestamp - lastDeficit > 3500 || clock < referenceClock - 25 || pace < referenceFps * .8)
        {
            referenceClock = clock;
            referenceSamples = 0;
        }
        lastDeficit = timestamp;
        if (clock <= referenceClock + 25)
        {
            referenceSamples = Math.Min(8, referenceSamples + 1);
            referenceFps += (pace - referenceFps) / referenceSamples;
            boostSamples = 0;
            return false;
        }
        boostSamples = Math.Min(6, boostSamples + 1);
        boostedFps += (pace - boostedFps) / boostSamples;
        double expectedGain = Math.Min(.1, .2 * (clock - referenceClock) / referenceClock);
        return requested > referenceClock && clock >= referenceClock + 175 && boostSamples >= 3 &&
            boostedFps < referenceFps * (1 + expectedGain) && timestamp - changedAt >= 750;
    }

    private string RestoreClock(int clock, double fps, long timestamp, bool uncertain = false)
    {
        retryAt = timestamp + (retryAt == 0 && (uncertain || timestamp < protectUntil) ? 8000 : 20000);
        limitedFps = fps;
        return Request(clock, timestamp);
    }

    private bool Comparable(Sample before, Sample after) =>
        before.Load > 0 && after.Load > 0 && Math.Abs(before.Load - after.Load) <= 16 &&
        Math.Abs(before.CpuLoad - after.CpuLoad) <= 10 && Math.Abs(before.Temperature - after.Temperature) <= 5 &&
        Math.Abs(after.Clock - requested) <= Math.Max(15, Math.Abs(requested - before.Clock) * .3) &&
        Math.Sign(after.Clock - before.Clock) == Math.Sign(requested - before.Clock);
}
