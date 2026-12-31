using System;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive
{
    internal sealed class iGPUControl
    {
        private sealed class LoadAverage
        {
            private readonly int[] _samples;
            private int _index, _count, _total;

            internal LoadAverage(int size) => _samples = new int[size];

            internal int Add(int load)
            {
                _total += load - _samples[_index];
                _samples[_index] = load;
                if (++_index == _samples.Length) _index = 0;
                if (_count < _samples.Length) _count++;
                return _total / _count;
            }
        }

        private readonly LoadAverage _recentLoad = new(2);
        private readonly LoadAverage _sustainedLoad = new(8);
        private int _lastClock;
        private string _command = "";

        internal string Update(AdaptiveGpuSettings settings, Services.AdaptiveReadings readings, int temperature)
        {
            int current = readings.GpuClock;
            int minimum = settings.Minimum;
            int maximum = settings.Maximum;
            if (!settings.Valid || !readings.IncludesGpuTuning || temperature <= 0 ||
                readings.GpuLoad is < 0 or > 100 || current is <= 0 or > 5000) return "";

            int load = _recentLoad.Add(readings.GpuLoad);
            int average = _sustainedLoad.Add(load);
            bool hot = temperature >= settings.Power.Temperature;
            bool canBoost = temperature <= settings.Power.Temperature - 5 &&
                readings.GpuMemoryClock >= 550 && readings.CpuClock > settings.CpuFloor;
            int next = current;
            if (hot)
            {
                if (current <= minimum) return "";
                next = Math.Min(_lastClock > 0 ? _lastClock : current, current) - 100;
            }
            else if (readings.CpuClock <= 0 || readings.GpuMemoryClock <= 0)
                return "";
            else if (canBoost && load > 92)
            {
                int step = current < maximum / 4 ? 75 : current < maximum / 3 ? 50 : current < maximum / 2 ? 35 : 25;
                next += step;
            }
            else if (canBoost && load >= 87 && _lastClock > 0)
                next = _lastClock;
            else if (current > minimum && (load < 87 || !canBoost))
            {
                if (load > 50) next -= 25;
                else if (load < 20) next -= 50;
            }
            else if (canBoost && average <= 40 && load > 60 && current < 650)
                next = (int)(maximum / 1.6);

            if (!canBoost)
            {
                if (current < minimum || _lastClock > 0 && _lastClock < minimum) return "";
                if (_lastClock > 0) next = Math.Min(next, _lastClock);
            }
            next = Math.Clamp(next, minimum, maximum);
            if (_command.Length == 0 || _lastClock < minimum || _lastClock > maximum || hot ||
                Math.Abs(next - _lastClock) >= 15)
            {
                _command = $"--gfx-clk={next} ";
                _lastClock = next;
            }
            return _command;
        }
    }
}

