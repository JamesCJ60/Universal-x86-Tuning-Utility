using System;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal sealed class AdaptivePowerProbe
{
    private readonly int step;
    private int before, trial, cleanTrials, misses;
    private double settled, elapsedTrial, verified, cooldown;
    private double lastFps, initialFps;
    private bool spare;

    internal AdaptivePowerProbe(int step) => this.step = step;

    internal bool IsActive => trial > 0;
    internal bool Failed { get; private set; }

    internal void Reset()
    {
        before = trial = cleanTrials = misses = 0;
        settled = elapsedTrial = verified = cooldown = lastFps = 0;
        Failed = false;
    }

    internal double Apply(PowerConditions conditions, double proposed, double minimum,
        double target, double margin, double elapsed, bool canTest)
    {
        Failed = false;
        int power = conditions.Milliwatts;
        double fps = conditions.FrameRate;
        bool onTarget = fps >= target - margin;
        bool falling = lastFps > 0 && fps < lastFps && fps + (fps - lastFps) * .5 / elapsed < target - margin;
        lastFps = fps;
        elapsed = Math.Min(.5, elapsed);
        cooldown = Math.Max(0, cooldown - elapsed);

        if (IsActive)
        {
            if (power != trial)
            {
                Reset();
                return proposed;
            }

            if (!canTest)
            {
                if (fps <= target + margin) return Restore(proposed, false);
                Reset();
                return proposed;
            }
            elapsedTrial += elapsed;
            if (!onTarget && ++misses >= 2) return Restore(proposed, true);
            if (onTarget && !falling)
            {
                verified += elapsed;
                if (verified >= (spare ? 1 : 2.5))
                {
                    trial = 0;
                    cleanTrials = misses == 0 && fps >= initialFps - margin * .5 ? cleanTrials + 1 : 0;
                    if (cleanTrials % 4 == 0) cooldown = 2;
                    return power;
                }
            }
            else verified = 0;
            if (elapsedTrial >= 4) return Restore(proposed, true);
            return power;
        }

        if (!canTest || !onTarget || falling || power <= minimum || proposed != power || cooldown > 0)
        {
            settled = 0;
            if (!canTest || proposed != power) cleanTrials = 0;
            return proposed;
        }

        spare = conditions.HasSpareCapacity;
        settled += elapsed;
        double delay = cleanTrials > 0 ? .5 : spare ? 1 : 2;
        if (settled < delay) return power;

        int reduction = step;
        if (spare && cleanTrials >= 4 && power >= 16000)
            reduction = power >= 40000 ? 2000 : 1000;
        int next = Math.Max((int)minimum, power - reduction);
        if (conditions.Gpu * power > 94d * next || conditions.Cpu * power > 80d * next)
        {
            settled = 0;
            return power;
        }
        before = power;
        initialFps = fps;
        trial = next;
        settled = elapsedTrial = verified = 0;
        misses = 0;
        return trial;
    }

    private double Restore(double proposed, bool failed)
    {
        Failed = failed;
        trial = cleanTrials = 0;
        settled = 0;
        cooldown = failed ? 5 : 2;
        return Math.Max(before, proposed);
    }
}
