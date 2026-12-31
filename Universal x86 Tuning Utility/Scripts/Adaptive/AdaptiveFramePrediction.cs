using System;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal struct AdaptiveFramePrediction
{
    private double previous, trend, lead, prediction;
    private double trendVariance, leadVariance, cross, trendResponse, leadResponse;
    private double error, variation;
    private int samples;
    private bool pending;

    internal void Pause()
    {
        previous = 0;
        pending = false;
    }

    internal double PredictLoss(double fps, double recent, double target)
    {
        double change = fps - previous;
        previous = fps;
        if (Math.Abs(change) > target * .12 || Math.Abs(fps - target) > target * .3)
        {
            pending = false;
            return 0;
        }

        if (pending)
        {
            const double decay = .94;
            trendVariance = decay * trendVariance + trend * trend;
            leadVariance = decay * leadVariance + lead * lead;
            cross = decay * cross + trend * lead;
            trendResponse = decay * trendResponse + trend * change;
            leadResponse = decay * leadResponse + lead * change;
            double miss = prediction - change;
            error = decay * error + miss * miss;
            variation = decay * variation + change * change;
            samples = Math.Min(64, samples + 1);
        }

        double priorTrend = pending ? trend : 0;
        pending = true;
        trend = change;
        lead = double.IsFinite(recent) ? Math.Clamp(recent - fps, -target * .05, target * .05) : 0;
        double ridge = Math.Max(.04, target * target * .0001);
        double a = trendVariance + ridge, b = leadVariance + ridge;
        double determinant = a * b - cross * cross;
        double trendWeight = (b * trendResponse - cross * leadResponse) / determinant;
        double leadWeight = (a * leadResponse - cross * trendResponse) / determinant;
        prediction = Math.Clamp(trendWeight * trend + leadWeight * lead, -target * .06, target * .06);

        if (samples < 8 || variation < ridge || error >= variation * .8 || prediction >= 0 ||
            trend >= -target * .002 || (priorTrend >= 0 && lead >= -target * .003))
            return 0;
        return -prediction * (1 - error / variation);
    }
}
