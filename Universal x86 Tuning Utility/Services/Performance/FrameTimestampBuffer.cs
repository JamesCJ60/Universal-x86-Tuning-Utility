using System;
using System.Buffers;
using System.Collections.Generic;

namespace Universal_x86_Tuning_Utility.Services.Performance
{
    internal sealed class FrameTimestampBuffer
    {
        private const int Capacity = 8192;
        private readonly double[] _timestamps = new double[Capacity];
        private readonly object _sync = new();
        private int _nextIndex;
        private int _count;
        private int _orderedCount;

        private readonly ulong[] _chains = new ulong[Capacity];
        private readonly Dictionary<ulong, int> _chainCounts = new();

        public bool HasDxgiEvents { get; set; }

        public void Add(double timestampMs, ulong chain = 0)
        {
            lock (_sync)
            {
                _orderedCount = _count > 0 && timestampMs >= _timestamps[(_nextIndex + Capacity - 1) % Capacity]
                    ? Math.Min(_orderedCount + 1, Capacity) : 1;
                _timestamps[_nextIndex] = timestampMs;
                _chains[_nextIndex] = chain;
                _nextIndex = (_nextIndex + 1) % Capacity;
                if (_count < Capacity)
                    _count++;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _nextIndex = 0;
                _count = 0;
                _orderedCount = 0;
                HasDxgiEvents = false;
            }
        }

        public FrameStatistics Calculate(double nowMs)
        {
            double[]? rented = null;
            try
            {
                ulong primary;
                int intervalCount = 0, recentCount = 0, shortCount = 0;
                double recentTotal = 0, shortTotal = 0, longest = 0, recentLongest = 0, previous = double.NaN;
                lock (_sync)
                {
                    if (_count < 2) return default;
                    double latest = _timestamps[(_nextIndex + Capacity - 1) % Capacity];
                    if (nowMs - latest > 1500) return default;

                    int count = WindowLength(nowMs - 5000);
                    if (count < 2) return default;
                    primary = PrimarySwapChain(latest);
                    rented = ArrayPool<double>.Shared.Rent(count - 1);
                    int first = _nextIndex + Capacity - count;
                    for (int i = 0; i < count; i++)
                    {
                        int index = (first + i) % Capacity;
                        if (primary != 0 && _chains[index] != primary) continue;
                        double current = _timestamps[index];
                        if (current < nowMs - 5000)
                            continue;

                        if (!double.IsNaN(previous))
                        {
                            double frameTime = current - previous;
                            if (frameTime is > 0 and < 1000)
                            {
                                rented[intervalCount++] = frameTime;
                                if (current >= nowMs - 500)
                                {
                                    recentTotal += frameTime;
                                    recentCount++;
                                    recentLongest = Math.Max(recentLongest, frameTime);
                                    if (current >= nowMs - 200)
                                    {
                                        shortTotal += frameTime;
                                        shortCount++;
                                        longest = Math.Max(longest, frameTime);
                                    }
                                }
                            }
                        }

                        previous = current;
                    }
                }

                if (intervalCount == 0)
                    return default;

                double recentFrameTime = 0;
                if (shortCount >= 4)
                {
                    double trimmedMean = (shortTotal - longest) / (shortCount - 1);
                    recentFrameTime = longest > 2 * trimmedMean ? trimmedMean : shortTotal / shortCount;
                }
                var intervals = rented.AsSpan(0, intervalCount);
                int onePercent = (int)Math.Ceiling(intervalCount * .01);
                int pointOnePercent = (int)Math.Ceiling(intervalCount * .001);
                if (recentCount == 0) intervals.Sort();
                else SortSlowest(intervals, onePercent);

                double currentFrameTime = recentCount > 0 ? recentTotal / recentCount : intervals[intervalCount / 2];
                double uninterrupted = 0;
                if (recentCount >= 5)
                {
                    double otherFrames = (recentTotal - recentLongest) / (recentCount - 1);
                    if (recentLongest > Math.Max(otherFrames * 2.5, otherFrames + 20))
                        uninterrupted = otherFrames;
                }
                double onePercentFrameTime = Average(intervals[^onePercent..]);
                double pointOnePercentFrameTime = Average(intervals[^pointOnePercent..]);

                return new FrameStatistics(
                    1000d / currentFrameTime,
                    currentFrameTime,
                    1000d / onePercentFrameTime,
                    onePercentFrameTime,
                    1000d / pointOnePercentFrameTime,
                    pointOnePercentFrameTime,
                    primary, previous)
                {
                    RecentFrameTimeMs = recentFrameTime,
                    UninterruptedFrameTimeMs = uninterrupted
                };
            }
            finally
            {
                if (rented != null) ArrayPool<double>.Shared.Return(rented);
            }
        }

        private int WindowLength(double since)
        {
            if (_orderedCount != _count) return _count;

            int low = 0, high = _count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                int index = (_nextIndex + Capacity - 1 - middle) % Capacity;
                if (_timestamps[index] < since) high = middle;
                else low = middle + 1;
            }
            return low;
        }

        private ulong PrimarySwapChain(double nowMs)
        {
            _chainCounts.Clear();
            ulong primary = 0;
            int highest = 0;
            for (int i = 0; i < _count; i++)
            {
                int index = (_nextIndex + Capacity - 1 - i) % Capacity;
                if (_timestamps[index] < nowMs - 500) break;
                ulong chain = _chains[index];
                if (chain == 0) continue;
                if (_chainCounts.Count == 0)
                {
                    if (primary == 0 || chain == primary)
                    {
                        primary = chain;
                        highest++;
                        continue;
                    }
                    _chainCounts[primary] = highest;
                }
                _chainCounts.TryGetValue(chain, out int count);
                _chainCounts[chain] = ++count;
                if (count > highest)
                {
                    highest = count;
                    primary = chain;
                }
            }
            return primary;
        }

        private static void SortSlowest(Span<double> intervals, int count)
        {
            var slowest = intervals[^count..];
            slowest.Sort();
            foreach (double time in intervals[..^count])
            {
                if (time <= slowest[0]) continue;
                int index = slowest.BinarySearch(time);
                if (index < 0) index = ~index;
                slowest[1..index].CopyTo(slowest);
                slowest[index - 1] = time;
            }
        }

        private static double Average(ReadOnlySpan<double> times)
        {
            double total = 0;
            foreach (double time in times) total += time;
            return total / times.Length;
        }
    }

    internal readonly record struct FrameStatistics(
        double Fps,
        double FrameTimeMs,
        double OnePercentLowFps,
        double OnePercentFrameTimeMs,
        double PointOnePercentLowFps,
        double PointOnePercentFrameTimeMs,
        ulong SwapChainAddress = 0,
        double LastPresentMs = 0)
    {
        internal double RecentFrameTimeMs { get; init; } = 0;
        internal double UninterruptedFrameTimeMs { get; init; } = 0;
    }
}
