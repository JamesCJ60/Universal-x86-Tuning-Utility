using System;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal sealed class AdaptivePowerController
{
    private readonly int step;
    private readonly double minPl, maxPl, lowT, highT;
    private double lastTime, surplusSeconds, missingFpsSeconds, previousTarget = double.NaN;
    private double observedPower = double.NaN, pendingRise, pendingCut;
    private double previousRecoveryFps = double.NaN;
    private double recoveryEvidence, desktopRemainder, economySettling;
    private double stableSeconds, gameplayPower;
    private double packagePower, dipPower, dipStartPower, dipFps, usualDip, reservePower, reserveUntil;
    private double lastSurplus = double.NegativeInfinity, lastDip = double.NegativeInfinity;
    private double lastPeak = double.NegativeInfinity, usualDipSeconds;
    private bool previousDeficit, delayedRecovery;
    private bool previousSurplus, previousPeak, cooling;
    private bool previousHasGame = true, previousCool;
    private double coolSeconds;
    private bool idle, previousIdleLoad;
    private double idleSeconds, busySeconds;
    private readonly AdaptiveResponseLearning learning = new();
    private AdaptiveFramePrediction forecast;
    private readonly AdaptivePowerProbe powerProbe;
    internal bool PowerTrialActive => powerProbe.IsActive;
    internal bool PowerTrialFailed => powerProbe.Failed;
    private LearningState? rememberedLearning;
    internal LearningState? CaptureLearning() => learning.Capture() ?? rememberedLearning;
    internal bool LearningMemoryRejected => learning.MemoryRejected;
    internal void RecallLearning(LearningState? state) => rememberedLearning = state is { IsValid: true } ? state : null;

    private const double RiseRate = 6000, CutRate = 3000, ThermalRate = 4000;
    private const double RecoveryRate = 12000;
    private const double GentleRate = 250, IdleCutRate = 500;
    private const double MaxElapsed = 1, SurplusDelay = 0.5, HistoryGap = 3;

    internal AdaptivePowerController(int minimum, int maximum, int temperature, int step, double now)
    {
        minPl = minimum;
        maxPl = maximum;
        highT = temperature;
        lowT = highT - 5;
        this.step = step;
        powerProbe = new AdaptivePowerProbe(step);
        lastTime = now;
    }

    internal void WaitForPower(double now)
    {
        lastTime = now;
        BreakSurplus();
    }

    internal void BreakSurplus()
    {
        lastPeak = double.NegativeInfinity;
        previousPeak = previousSurplus = false;
        surplusSeconds = 0;
        forecast.Pause();
    }

    internal double AdjustPowerLimit(double now, PowerConditions conditions, int packageWatts, double recentFps,
        double tgtFps, double margin, bool hasGame, bool powerStable, bool allowReduction, bool allowRise,
        bool allowTrial, bool frameRateLimited, bool confirmedDeficit, bool learn)
    {
        var (cpuUsage, gpuUsage, hottest, current) = conditions;
        double curFps = conditions.FrameRate;
        if (hasGame != previousHasGame)
        {
            powerProbe.Reset();
            ResetFpsHistory();
            coolSeconds = 0;
            previousCool = false;
            previousHasGame = hasGame;
            desktopRemainder = 0;
            idle = previousIdleLoad = false;
            idleSeconds = busySeconds = 0;
        }

        double power = Math.Clamp(current, minPl, maxPl);
        double elapsed = now - lastTime;
        if (!double.IsFinite(now) || !double.IsFinite(elapsed) || elapsed < 0)
        {
            learning.Reset();
            ResetFpsHistory();
            coolSeconds = 0;
            previousCool = false;
            previousIdleLoad = false;
            idleSeconds = busySeconds = 0;
            if (double.IsFinite(now))
                lastTime = now;
            return power;
        }
        lastTime = now;
        if (elapsed > MaxElapsed)
        {
            if (elapsed > HistoryGap) learning.Reset();
            ResetFpsHistory(true);
            powerProbe.Reset();
            coolSeconds = 0;
            previousCool = false;
            previousIdleLoad = false;
            idleSeconds = busySeconds = 0;
        }
        double dt = Math.Min(elapsed, MaxElapsed);
        if (!hasGame)
        {
            learning.Reset();
            ResetFpsHistory();
            bool validCpuUsage = double.IsFinite(cpuUsage) && cpuUsage >= 0 && cpuUsage <= 100;
            bool validGpuUsage = double.IsFinite(gpuUsage) && gpuUsage >= 0 && gpuUsage <= 100;
            bool idleLoad = validCpuUsage && cpuUsage <= 12 && (!validGpuUsage || gpuUsage <= 10);
            bool busy = validCpuUsage && cpuUsage >= 20 || validGpuUsage && gpuUsage >= 20;
            busySeconds = busy ? Math.Min(1, busySeconds + dt) : 0;
            if (busy)
            {
                idle = false;
                idleSeconds = 0;
                previousIdleLoad = false;
            }
            else
            {
                idleSeconds = idleLoad && previousIdleLoad ? idleSeconds + dt : 0;
                previousIdleLoad = idleLoad;
            }
            double idleCutSeconds = dt;
            if (!idle && idleSeconds >= 5)
            {
                idle = true;
                idleCutSeconds = Math.Min(dt, idleSeconds - 5);
            }
            bool cool = hottest <= highT - 2;
            if (hottest >= highT)
            {
                cooling = true;
                coolSeconds = 0;
                previousCool = false;
            }
            else
            {
                coolSeconds = cool && previousCool ? coolSeconds + dt : 0;
                previousCool = cool;
            }

            double riseSeconds = dt;
            if (cooling)
            {
                riseSeconds = Math.Min(dt, Math.Max(0, coolSeconds - 2));
                if (coolSeconds >= 2)
                    cooling = false;
            }

            double thermalDelta = 0;
            if (hottest >= highT)
                thermalDelta = -Math.Min(8000, ThermalRate + (hottest - highT) * 500) * dt;
            else if (hottest > highT - 1)
                thermalDelta = -500 * SmoothStep(hottest - (highT - 1)) * dt;
            else if (idle && validCpuUsage)
                thermalDelta = -IdleRate(power - minPl) * idleCutSeconds;
            else if (validCpuUsage && busySeconds >= .75 && cool && !cooling)
                thermalDelta = NoGameRiseRate(highT - 2 - hottest, maxPl - power) * riseSeconds;
            if (hottest <= highT - 1 && (thermalDelta < 0 && !allowReduction || thermalDelta > 0 && !allowRise))
                thermalDelta = 0;
            return QuantiseDesktop(power, power + thermalDelta);
        }
        bool canRise = hottest <= lowT;

        if (hottest >= highT)
            cooling = true;
        else if (canRise)
            cooling = false;

        bool validFps = double.IsFinite(curFps) && curFps > 0 && double.IsFinite(tgtFps) && tgtFps > 0;
        if (tgtFps != previousTarget)
        {
            if (!powerProbe.IsActive) powerProbe.Reset();
            ResetFpsHistory();
            learning.Reset();
        }
        previousTarget = tgtFps;
        missingFpsSeconds = validFps ? 0 : missingFpsSeconds + elapsed;
        if (missingFpsSeconds > 1.5)
            ResetFpsHistory(true);
        economySettling = Math.Max(0, economySettling - elapsed);
        if (double.IsFinite(observedPower) && power < observedPower)
            economySettling = .75;
        bool unchanged = power == observedPower;
        bool confirmedRise = double.IsFinite(observedPower) && power > observedPower;
        bool awaitingResponse = confirmedDeficit && confirmedRise && power - observedPower >= 500 && validFps &&
            double.IsFinite(previousRecoveryFps) && elapsed <= 1.5 &&
            curFps <= previousRecoveryFps + Math.Max(.1, tgtFps * .0025);
        if (awaitingResponse)
            delayedRecovery = true;
        if (double.IsFinite(observedPower) && power >= observedPower && elapsed <= HistoryGap)
        {
            double unsettled = pendingRise + power - observedPower;
            double recovered = validFps && double.IsFinite(previousRecoveryFps)
                ? Math.Max(0, curFps - previousRecoveryFps) * power / curFps : 0;
            pendingRise = Math.Min(unsettled * Math.Exp(-elapsed / (delayedRecovery ? 2.5 : .6)), Math.Max(0, unsettled - recovered));
        }
        else
            pendingRise = 0;
        if (validFps && curFps > tgtFps && power <= observedPower && elapsed <= HistoryGap &&
            double.IsFinite(previousRecoveryFps))
        {
            double seen = Math.Max(0, previousRecoveryFps - curFps) * observedPower / previousRecoveryFps;
            pendingCut = Math.Max(0, pendingCut + observedPower - power - seen) * (1 - .25 * dt);
            if (pendingCut < step * .05) pendingCut = 0;
        }
        else
            pendingCut = 0;
        observedPower = power;
        double recoveryFps = curFps;
        double economyFps = curFps;
        if (validFps && double.IsFinite(previousRecoveryFps) && elapsed > 0 && elapsed <= 1)
        {
            recoveryFps = Math.Max(1, curFps + Math.Clamp((curFps - previousRecoveryFps) * Math.Min(1, .5 / elapsed),
                -tgtFps * .15, 0));
            if (confirmedDeficit && delayedRecovery && curFps > previousRecoveryFps)
                recoveryFps += Math.Min(tgtFps * .1, (curFps - previousRecoveryFps) * Math.Min(1, .5 / elapsed)) *
                    SmoothStep((tgtFps - curFps) / tgtFps / .1 - .5);
            economyFps = curFps + Math.Clamp((curFps - previousRecoveryFps) / elapsed, -tgtFps * .25, 0);
        }
        if (recentFps > 0) economyFps = Math.Min(economyFps, recentFps);
        previousRecoveryFps = validFps ? curFps : double.NaN;
        if (validFps && curFps >= tgtFps - margin)
            delayedRecovery = false;
        bool deficit = validFps && curFps < tgtFps - margin && canRise && !cooling && allowRise && dt > 0;
        recoveryEvidence = deficit && previousDeficit && confirmedRise && elapsed <= 1.5
            ? Math.Min(1, recoveryEvidence + dt) : deficit && confirmedDeficit ? frameRateLimited ? 1 : .75 : 0;
        previousDeficit = deficit;
        double recoveryStep = Math.Min(1000 + 2000 * recoveryEvidence, (2000 + 4000 * recoveryEvidence) * dt);
        if (delayedRecovery)
            recoveryStep = Math.Min(recoveryStep,
                (confirmedDeficit && gpuUsage >= 75 && curFps < tgtFps * .9 ? 4000 : 2000) * dt);
        bool cpuBusy = cpuUsage is >= 70 and <= 100;
        bool loaded = gpuUsage is >= 85 and <= 100 || cpuBusy;
        bool onTarget = learn && powerStable && canRise && unchanged && loaded && !powerProbe.IsActive &&
            Math.Abs(curFps - tgtFps) <= margin && recentFps >= tgtFps - margin && elapsed <= 1;
        stableSeconds = onTarget ? stableSeconds + dt : 0;
        if (stableSeconds >= 1.5)
            gameplayPower = Math.Max(power, gameplayPower - dt * 250);
        if (confirmedDeficit && deficit && !frameRateLimited && loaded && gameplayPower > power &&
            curFps < tgtFps * .85 && recentFps < tgtFps * .85)
        {
            double headroom = gameplayPower - power - pendingRise;
            recoveryStep = Math.Max(recoveryStep, Math.Min(headroom, Math.Min(4000, 8000 * dt)));
        }
        bool surplus = validFps && allowReduction && curFps > tgtFps + margin &&
            (!double.IsFinite(recentFps) || recentFps > tgtFps + margin);
        bool strongSurplus = surplus && economyFps >= tgtFps * 1.3 && recentFps >= tgtFps * 1.25;
        packagePower = packageWatts is > 0 and <= 300
            ? Math.Max(packageWatts * 1000d, packagePower - 1500 * dt) : 0;
        bool recentDip = now - lastDip <= 3.5;
        double demand = recentDip ? Math.Max(dipPower, packagePower) : packagePower;
        double unused = packagePower > 0 ? power - demand - Math.Max(1000, demand * .1) : 0;
        bool sparePower = packagePower > 0 && unused >= 0 &&
            (!loaded || recentDip && dipPower > 0 && dipStartPower - dipPower >= step);
        bool peak = surplus && powerStable && canRise && elapsed is > 0 and <= 1 &&
            curFps >= tgtFps * 1.1 && recentFps >= tgtFps * 1.1;
        bool repeated = peak && lastDip > lastPeak && now - lastPeak <= 4 && dipFps >= tgtFps * .84;
        bool rebound = peak && (previousPeak || repeated) && (!loaded || sparePower);
        bool quickCut = rebound && (unused >= step || !loaded && previousPeak &&
            (strongSurplus || usualDip > 0 && now - lastDip <= 2.5));
        if (rebound) RecordRebound(now, power, tgtFps);
        if (peak) lastPeak = now;
        if (validFps && powerStable && curFps < tgtFps * .98 && recentFps < tgtFps * .98)
            RecordDip(now, power, curFps);
        bool similarDip = usualDip > 0 && Math.Min(curFps, recentFps) >= usualDip - tgtFps * .02;
        bool briefDip = similarDip && now - lastSurplus <= usualDipSeconds + .5 && !frameRateLimited &&
            curFps >= tgtFps * .84 && recentFps >= tgtFps * .84 &&
            (conditions.HasSpareCapacity || sparePower);
        bool canLearn = learn && validFps && canRise && !cooling && !powerProbe.IsActive &&
            elapsed > 0 && elapsed <= 1 && powerStable && !frameRateLimited;
        double expectedLoss = 0;
        if (canLearn && unchanged && economySettling == 0 && pendingRise < step * .25)
            expectedLoss = forecast.PredictLoss(curFps, recentFps, tgtFps);
        else
            forecast.Pause();
        bool atRisk = expectedLoss >= margin * .5 && curFps - expectedLoss < tgtFps - margin;
        if (canLearn && learning.Observations == 0 && rememberedLearning.HasValue)
            learning.Recall(rememberedLearning.Value);
        if (learn)
        {
            if (!canLearn || unchanged || elapsed >= .5)
                learning.Observe(now, power / 1000, curFps, cpuUsage, gpuUsage, canLearn);
            else if (double.IsFinite(recentFps))
                learning.Observe(now, power / 1000, recentFps, cpuUsage, gpuUsage, true);
        }
        if (learning.MemoryRejected)
            rememberedLearning = null;
        else if (learning.Capture() is { } reliable)
            rememberedLearning = reliable;
        double oldSurplusSeconds = surplusSeconds;
        if (validFps)
        {
            surplusSeconds = surplus && previousSurplus ? surplusSeconds + dt : 0;
            previousSurplus = surplus;
        }

        double delta = 0;
        double recoveryBudget = 0;
        double response = canLearn ? learning.Response(power / 1000, curFps) : curFps * 1000 / power;
        if (hottest >= highT)
        {
            delta = -Math.Min(8000, ThermalRate + (hottest - highT) * 500) * dt;
            ResetFpsHistory();
        }
        else if (validFps && curFps < tgtFps - margin && canRise && !cooling && !briefDip)
        {
            double rate = 2000 + (RecoveryRate - 2000) * SmoothStep(
                (tgtFps - recoveryFps - margin) / Math.Max(1, tgtFps * .2 - margin));
            double required = (tgtFps + (frameRateLimited ? margin : 0) - recoveryFps) * curFps / recoveryFps;
            recoveryBudget = Math.Max(0, required * 1000 / response - pendingRise * tgtFps / recoveryFps);
            delta = Math.Min(recoveryBudget, BoundRate(rate, maxPl - power) * dt);
        }
        else if (atRisk && allowRise && loaded)
        {
            recoveryBudget = step;
            delta = Math.Min(step, (tgtFps - curFps + expectedLoss) * 1000 / response);
        }
        else if (surplus && (!peak || previousPeak) && economyFps > tgtFps + margin && surplusSeconds > SurplusDelay &&
            (economySettling == 0 || economyFps > tgtFps * 1.15))
        {
            double cutSeconds = Math.Min(dt, surplusSeconds - Math.Max(SurplusDelay, oldSurplusSeconds));
            double cutRate = strongSurplus && surplusSeconds >= 1.5 && conditions.HasSpareCapacity && !atRisk ? 5000 : CutRate;
            delta = -BoundRate(FpsRate(economyFps - tgtFps, tgtFps, margin, cutRate), power - minPl) * cutSeconds;
        }
        if (quickCut && !atRisk)
        {
            double cut = Math.Min(Math.Floor(unused / step) * step, Math.Min(4000, 8000 * dt));
            if (!loaded && previousPeak) cut = Math.Max(cut, strongSurplus ? CutRate * dt : step);
            delta = Math.Min(delta, -cut);
        }
        previousPeak = peak;

        if (delta > 0)
            delta = Math.Min(delta, Math.Min(recoveryBudget, recoveryStep));
        if (hottest < highT && (delta < 0 && !allowReduction || delta > 0 && !allowRise))
            delta = 0;
        if (frameRateLimited && hottest < highT && delta < 0)
            delta = Math.Max(-500, delta);
        double result = Math.Clamp(power + delta, minPl, maxPl);
        if (result != power)
        {
            double change = Math.Max(step, Math.Ceiling((Math.Abs(result - power) - .5) / step) * step);
            if (result < power && hottest < highT && validFps)
            {
                double headroom = Math.Min(economyFps, curFps - expectedLoss) - tgtFps;
                double reserve = conditions.HasSpareCapacity ? 0 : margin * .5;
                double affordable = (headroom - reserve) * 1000 / response - pendingCut;
                if (quickCut && unused >= step)
                {
                    double measured = Math.Min(curFps, recentFps) - tgtFps - reserve;
                    affordable = Math.Max(affordable, Math.Min(unused, measured * 1000 / response - pendingCut));
                }
                if (now - lastDip <= 2.5 && (!loaded || cpuBusy && dipPower > 0))
                {
                    double floor = dipPower > 0 ? dipPower - step : dipStartPower - 2500;
                    if (cpuBusy) floor = dipPower;
                    if (now < reserveUntil) floor = Math.Max(floor, reservePower);
                    affordable = Math.Min(affordable, power - floor);
                }
                change = Math.Min(change, Math.Floor(Math.Max(0, affordable) / step) * step);
            }
            result = Math.Clamp(power + Math.Sign(result - power) * change, minPl, maxPl);
        }
        if (!powerStable || !canRise || !validFps || elapsed is <= 0 or > 1.5)
        {
            powerProbe.Reset();
            return result;
        }
        return powerProbe.Apply(conditions, result, minPl, tgtFps, margin, elapsed, allowTrial && !atRisk);
    }

    private void RecordDip(double now, double power, double fps)
    {
        if (now - lastDip > 4 || lastDip < lastSurplus)
        {
            if (now - lastDip > 4) usualDip = usualDipSeconds = reserveUntil = 0;
            dipPower = 0;
            dipStartPower = power;
            dipFps = fps;
        }
        dipFps = Math.Min(dipFps, fps);
        dipPower = Math.Max(dipPower, Math.Min(power, packagePower));
        lastDip = now;
    }

    private void RecordRebound(double now, double power, double target)
    {
        if (lastDip > lastSurplus && now - lastDip <= 1.5)
        {
            if (usualDip > 0 && dipFps < usualDip - target * .02)
            {
                reservePower = Math.Min(power, dipStartPower + step);
                reserveUntil = now + 15;
            }
            if (dipFps >= target * .84)
            {
                usualDip = Math.Max(dipFps, usualDip * .995);
                double duration = Math.Min(3, lastDip - lastSurplus);
                usualDipSeconds = Math.Max(duration, usualDipSeconds * .75);
            }
        }
        lastSurplus = now;
    }

    private double QuantiseDesktop(double power, double proposed)
    {
        double change = proposed - power;
        if (change == 0 || Math.Sign(change) != Math.Sign(desktopRemainder))
            desktopRemainder = 0;
        desktopRemainder += change;
        double delta = Math.Floor((Math.Abs(desktopRemainder) + .001) / step) * step * Math.Sign(desktopRemainder);
        desktopRemainder -= delta;
        return Math.Clamp(power + delta, minPl, maxPl);
    }

    private static double SmoothStep(double distance)
    {
        double x = Math.Clamp(distance, 0, 1);
        return x * x * (3 - 2 * x);
    }

    private static double FpsRate(double error, double target, double margin, double cap) =>
        GentleRate + (cap - GentleRate) * SmoothStep((error - margin) / Math.Max(1, target * 0.35 - margin));

    private static double BoundRate(double rate, double remaining) =>
        Math.Min(rate, Math.Max(0, remaining));

    private static double NoGameRiseRate(double headroom, double remaining) =>
        SmoothStep(headroom / 10) *
        (GentleRate + (RiseRate - GentleRate) * SmoothStep(remaining / 10000));

    private static double IdleRate(double remaining) =>
        50 + (IdleCutRate - 50) * SmoothStep(remaining / 5000);

    private void ResetFpsHistory(bool preserveTarget = false)
    {
        forecast = default;
        surplusSeconds = 0;
        lastPeak = lastSurplus = lastDip = double.NegativeInfinity;
        packagePower = dipPower = dipStartPower = dipFps = usualDip = usualDipSeconds = 0;
        reservePower = reserveUntil = 0;
        missingFpsSeconds = 0;
        previousPeak = previousSurplus = false;
        if (!preserveTarget) previousTarget = double.NaN;
        observedPower = double.NaN;
        pendingRise = pendingCut = 0;
        previousRecoveryFps = double.NaN;
        recoveryEvidence = 0;
        stableSeconds = 0;
        economySettling = 0;
        previousDeficit = false;
        delayedRecovery = false;
    }
}
