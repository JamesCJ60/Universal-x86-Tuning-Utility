using System.Diagnostics;

namespace Universal_x86_Tuning_Utility.SuperResolution.Graphics;

internal struct GeneratedFrameBudget
{
    private const double BudgetShare = 0.6;
    private const double RetryMilliseconds = 125;
    private double _costMilliseconds;
    private long _nextRetry;

    public void Observe(double milliseconds, long now)
    {
        if (!(milliseconds > 0) || !double.IsFinite(milliseconds))
            return;

        double cost = Math.Max(0.05, milliseconds);
        _costMilliseconds = _costMilliseconds > 0
            ? Math.Min(cost, _costMilliseconds * 2)
            : cost;
        _nextRetry = now + (long)(RetryMilliseconds * Stopwatch.Frequency / 1000);
    }

    public int Limit(int fitted, double remainingMilliseconds, long now)
    {
        if (fitted <= 0 || remainingMilliseconds <= 0)
            return 0;
        if (_costMilliseconds <= 0)
            return fitted;

        int affordable = (int)Math.Min(fitted, remainingMilliseconds * BudgetShare / _costMilliseconds);
        if (affordable > 0 || now < _nextRetry)
            return affordable;

        _nextRetry = now + (long)(RetryMilliseconds * Stopwatch.Frequency / 1000);
        return 1;
    }
}
