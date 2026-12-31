using System;

namespace Universal_x86_Tuning_Utility.Scripts.Adaptive;

internal sealed class CPUControl
{
    private int? _power;
    private int _curve, _previousLoad = -1;
    private string _curveCommand = "";

    internal void Reset(int? milliwatts)
    {
        _power = milliwatts;
        _curve = 0;
        _previousLoad = -1;
        _curveCommand = "";
    }

    internal int UpdatePowerLimit(AdaptivePowerSettings settings, int temperature, int load, int? applied)
    {
        int minimum = Family.IsSmu8 ? 5000 : 8000;
        bool canBoost = temperature > 0 && temperature <= settings.Temperature - 5;
        int current = _power ?? applied ?? (canBoost ? settings.Maximum : minimum);
        if (!canBoost && applied > 0) current = Math.Min(current, applied.Value);
        if (!canBoost) minimum = Math.Clamp(current, 5000, minimum);
        current = Math.Clamp(current / 1000 * 1000, minimum, settings.Maximum);
        if (temperature <= 0)
            current = minimum;
        else if (temperature >= settings.Temperature - 2)
            current = Math.Max(minimum, current - 2000);
        else if (canBoost && load is > 10 and <= 100)
            current = Math.Min(settings.Maximum, current + 2000);

        _power = current;
        return current;
    }

    internal string CurveOptimiserLimit(int load, int maximum)
    {
        if (load is < 0 or > 100) return "";
        maximum = Math.Clamp(maximum, 0, 50);
        int limit = load is >= 10 and < 80 ? Math.Max(0, maximum - 2) : maximum;
        int offset = _curve;
        if (_previousLoad < 0)
        {
            _previousLoad = 100;
            offset = limit;
        }

        if (load > _previousLoad + 10)
        {
            offset++;
            _previousLoad += 10;
        }
        else if (load < _previousLoad - 10)
        {
            offset--;
            _previousLoad -= 10;
        }

        offset = load < 5 ? 0 : load > 80 ? maximum : Math.Clamp(offset, 0, limit);
        if (offset != _curve || _curveCommand.Length == 0)
        {
            _curve = offset;
            _curveCommand = $"--set-coall={(offset == 0 ? 0 : 0x100000 - offset)} ";
        }
        return _curveCommand;
    }
}
