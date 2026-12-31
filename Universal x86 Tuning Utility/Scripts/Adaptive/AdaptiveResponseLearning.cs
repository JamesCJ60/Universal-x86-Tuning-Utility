using System;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal readonly record struct LearningState(double MeanPower, double MeanFps, double PowerVariance,
    double FpsVariance, double Covariance, int Observations, double CpuLoad, double? GpuLoad)
{
    internal bool IsValid => double.IsFinite(MeanPower) && MeanPower is > 0 and <= 1000 &&
        double.IsFinite(MeanFps) && MeanFps is > 0 and <= 10000 &&
        double.IsFinite(PowerVariance) && PowerVariance is >= .5 and <= 1000000 &&
        double.IsFinite(FpsVariance) && FpsVariance is > 0 and <= 100000000 &&
        double.IsFinite(Covariance) && Covariance > 0 &&
        Covariance * Covariance <= PowerVariance * FpsVariance * 1.000001 &&
        Covariance * Covariance / (PowerVariance * FpsVariance) >= .75 &&
        Covariance / PowerVariance is >= .1 and <= 100 && Observations is >= 15 and <= 10000 &&
        double.IsFinite(CpuLoad) && CpuLoad is >= 0 and <= 100 &&
        (!GpuLoad.HasValue || double.IsFinite(GpuLoad.Value) && GpuLoad.Value is >= 0 and <= 100);
}

internal sealed class AdaptiveResponseLearning
{
    private double lastTime = double.NaN, lastCpu = double.NaN, lastGpu = double.NaN, lastWatts;
    private double meanPower, meanFps, powerVariance, fpsVariance, covariance;
    private int observations;
    private int badPredictions;
    private bool qualified;
    private int memoryChecks;
    private double rememberedCpu, rememberedGpu;

    internal bool MemoryRejected { get; private set; }
    private double FpsPerWatt => powerVariance > 0 ? covariance / powerVariance : double.NaN;
    internal int Observations => observations;

    internal void Reset()
    {
        lastTime = lastCpu = lastGpu = double.NaN;
        meanPower = meanFps = powerVariance = fpsVariance = covariance = 0;
        observations = badPredictions = 0;
        qualified = false;
        memoryChecks = 0;
        MemoryRejected = false;
    }

    internal LearningState? Capture() => qualified && badPredictions == 0 && memoryChecks == 0
        ? new(meanPower, meanFps, powerVariance, fpsVariance, covariance, observations, lastCpu,
            double.IsFinite(lastGpu) && lastGpu is >= 0 and <= 100 ? lastGpu : null) : null;

    internal bool Recall(LearningState state)
    {
        Reset();
        if (!state.IsValid)
            return false;
        meanPower = state.MeanPower;
        meanFps = state.MeanFps;
        powerVariance = state.PowerVariance;
        fpsVariance = state.FpsVariance;
        covariance = state.Covariance;
        observations = Math.Min(state.Observations, 100);
        rememberedCpu = state.CpuLoad;
        rememberedGpu = state.GpuLoad ?? double.NaN;
        memoryChecks = 3;
        return true;
    }

    internal void Observe(double time, double watts, double fps, double cpu, double gpu, bool valid)
    {
        if (!valid || !double.IsFinite(time) || !double.IsFinite(watts) || watts <= 0 || watts > 1000 ||
            !double.IsFinite(fps) || fps <= 0 || fps > 10000 || !double.IsFinite(cpu) || cpu < 0 || cpu > 100)
        {
            Reset();
            return;
        }
        if (double.IsFinite(lastTime) && (time < lastTime || time - lastTime > 5 ||
            Math.Abs(cpu - lastCpu) > 20 || (double.IsFinite(gpu) && double.IsFinite(lastGpu) && Math.Abs(gpu - lastGpu) > 20)))
            Reset();
        double elapsed = double.IsFinite(lastTime) ? time - lastTime : 2;
        if (elapsed < .5 || elapsed < 2 && watts == lastWatts)
            return;
        bool predictionMissed = (memoryChecks > 0 || qualified || badPredictions > 0) &&
            Math.Abs(fps - (meanFps + FpsPerWatt * (watts - meanPower))) > Math.Max(5, meanFps * .15);
        if (memoryChecks > 0)
        {
            bool comparable = Math.Abs(cpu - rememberedCpu) <= 20 &&
                (!double.IsFinite(rememberedGpu) || double.IsFinite(gpu) && Math.Abs(gpu - rememberedGpu) <= 20);
            if (!comparable)
            {
                Reset();
                predictionMissed = false;
            }
            else if (!predictionMissed) memoryChecks--;
        }
        badPredictions = predictionMissed ? badPredictions + 1 : 0;
        if (badPredictions >= 3)
        {
            Reset();
            MemoryRejected = true;
        }
        lastTime = time;
        lastWatts = watts;
        lastCpu = cpu;
        lastGpu = gpu;
        if (badPredictions > 0) return;
        if (observations == 0)
        {
            meanPower = watts;
            meanFps = fps;
            observations = 1;
            return;
        }

        double alpha = .04 * Math.Min(2, elapsed);
        double dp = watts - meanPower, df = fps - meanFps;
        meanPower += alpha * dp;
        meanFps += alpha * df;
        powerVariance = (1 - alpha) * (powerVariance + alpha * dp * dp);
        fpsVariance = (1 - alpha) * (fpsVariance + alpha * df * df);
        covariance = (1 - alpha) * (covariance + alpha * dp * df);
        observations = Math.Min(10000, observations + 1);
        double confidence = powerVariance > 0 && fpsVariance > 0 ? covariance * covariance / (powerVariance * fpsVariance) : 0;
        qualified = memoryChecks == 0 && observations >= 15 && powerVariance >= .5 && confidence >= .75 && FpsPerWatt is >= .1 and <= 100;
        if (qualified && badPredictions == 0)
            MemoryRejected = false;
    }

    internal double Response(double watts, double fps)
    {
        double proportional = fps / watts;
        if (!qualified || badPredictions > 0 || memoryChecks > 0) return proportional;
        double residual = Math.Abs(fps - (meanFps + FpsPerWatt * (watts - meanPower)));
        double confidence = covariance * covariance / (powerVariance * fpsVariance);
        double weight = Math.Clamp((confidence - .75) * 4, 0, 1) *
            Math.Max(0, 1 - residual / Math.Max(5, meanFps * .15));
        double measured = Math.Clamp(FpsPerWatt, proportional * .4, proportional * 2);
        return proportional + weight * (measured - proportional);
    }
}
