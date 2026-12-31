using System;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal sealed class AdaptivePerformanceTarget
{
    private double lastTime = double.NaN;
    private double mean, variance, evidence, initialCpu, initialGpu;
    private double plateau, disturbed, checkStarted, retryAt;
    private int initialPower;

    internal bool IsLimited { get; private set; }
    internal bool CanProbe => plateau > 0 && disturbed == 0 && retryAt == 0;
    internal int? CheckPower { get; private set; }

    internal void WaitForPower(double now)
    {
        if (checkStarted > 0) checkStarted += now - lastTime;
        lastTime = now;
    }

    internal double Update(double target, PowerConditions conditions, double now,
        bool powerStable, bool atMaximum, bool testing)
    {
        double fps = conditions.FrameRate;
        double elapsed = now - lastTime;
        lastTime = now;
        CheckPower = null;
        if (!powerStable || !conditions.CanTrack || fps < 10 || elapsed is <= 0 or > 1.5)
        {
            Clear();
            return target;
        }

        double margin = Math.Max(.5, target * .01);
        bool changedLoad = Math.Abs(conditions.Cpu - initialCpu) > 15 || Math.Abs(conditions.Gpu - initialGpu) > 15 ||
            double.IsNaN(initialGpu) != double.IsNaN(conditions.Gpu);
        if (plateau > 0)
            return TrackPlateau(target, conditions, now, elapsed, changedLoad, atMaximum, testing);

        if (testing || fps > target * 1.25)
        {
            Clear();
            return target;
        }

        double difference = fps - mean;
        if (mean == 0 || changedLoad || Math.Abs(difference) > Math.Max(.5, mean * .015))
        {
            mean = fps;
            RememberLoad(conditions);
            variance = evidence = 0;
            return target;
        }

        double weight = Math.Min(.25, elapsed * .5);
        mean += weight * difference;
        variance = (1 - weight) * (variance + weight * difference * difference);
        double spread = conditions.HasSpareCapacity ? Math.Max(.18, mean * .006) : Math.Max(.12, mean * .0035);
        if (variance > spread * spread)
        {
            RememberLoad(conditions);
            evidence = 0;
            return target;
        }
        evidence += Math.Min(.5, elapsed);
        bool belowTarget = mean < target - margin;
        bool distant = mean < target - Math.Max(1, target * .03);
        if (belowTarget && !conditions.HasSpareCapacity)
        {
            double increase = conditions.Milliwatts - initialPower;
            if (!distant || evidence < 1.5 || increase < Math.Max(3000, initialPower * .12)) return target;
            if (evidence < 4)
            {
                CheckPower = conditions.Milliwatts;
                return target;
            }
            retryAt = now + 15;
            CheckPower = Math.Max(initialPower + 1000, conditions.Milliwatts - 4000);
        }
        else if (evidence < 4) return target;
        else if (belowTarget)
        {
            double rise = distant ? Math.Max(1500, initialPower * .08) : Math.Max(500, initialPower * .03);
            bool unresponsive = conditions.Milliwatts - initialPower >= rise && evidence >= (distant ? 8 : 4);
            bool atCeiling = atMaximum && evidence >= 12;
            if (!unresponsive && !atCeiling) return target;
        }

        plateau = mean;
        RememberLoad(conditions);
        IsLimited = plateau <= target + margin;
        return belowTarget ? plateau : target;
    }

    private double TrackPlateau(double target, PowerConditions conditions, double now, double elapsed,
        bool changedLoad, bool atMaximum, bool testing)
    {
        double tolerance = Math.Max(.5, plateau * .015);
        bool lifted = conditions.FrameRate > plateau + tolerance;
        bool dropped = conditions.FrameRate < plateau - tolerance;
        bool lowerCap = plateau < target - Math.Max(.5, target * .01);
        bool workloadChanged = retryAt > 0 && changedLoad;
        bool checkFailed = dropped && (checkStarted > 0 || retryAt > 0);
        if (lifted || checkFailed || workloadChanged)
        {
            Clear();
            return target;
        }
        if (checkStarted > 0)
        {
            CheckPower = conditions.Milliwatts;
            if (now - checkStarted >= 2)
            {
                CheckPower = initialPower;
                RememberLoad(conditions with { Milliwatts = initialPower });
                disturbed = checkStarted = 0;
                retryAt = conditions.HasSpareCapacity ? 0 : now + (retryAt > 0 ? 30 : 10);
            }
            return plateau;
        }
        if (!testing)
        {
            bool increasedLoad = conditions.LoadIncreased(initialCpu, initialGpu);
            if (lowerCap && increasedLoad && conditions.Milliwatts < initialPower)
                initialPower = conditions.Milliwatts;
            bool recheck = retryAt > 0 && now >= retryAt || increasedLoad && disturbed >= .25;
            if (lowerCap && recheck && conditions.Milliwatts == initialPower && !atMaximum && !dropped)
            {
                checkStarted = now;
                CheckPower = initialPower + 1000;
                return plateau;
            }
            if (!dropped && (conditions.Milliwatts != initialPower || changedLoad && disturbed >= 1.5))
            {
                RememberLoad(conditions);
                changedLoad = false;
            }
            disturbed = dropped || changedLoad ? disturbed + elapsed : 0;
            bool sharpDrop = conditions.FrameRate < plateau * .9 || increasedLoad && lowerCap;
            if (dropped && disturbed >= (sharpDrop ? .5 : 2))
            {
                Clear();
                return target;
            }
        }
        return lowerCap ? plateau : target;
    }

    private void RememberLoad(PowerConditions conditions)
    {
        initialPower = conditions.Milliwatts;
        initialCpu = conditions.Cpu;
        initialGpu = conditions.Gpu;
    }

    private void Clear()
    {
        mean = plateau = evidence = variance = disturbed = checkStarted = retryAt = 0;
        CheckPower = null;
        IsLimited = false;
    }
}
