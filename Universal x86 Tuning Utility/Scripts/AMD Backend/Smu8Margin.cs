using System;

namespace Universal_x86_Tuning_Utility.Scripts.AMD_Backend;

internal static class Smu8Margin
{
    private const int MinimumOffset = -50;
    private const int OffsetRange = 0x100000;
    private const float MaximumGuardband = 0.5f;
    private const float MaximumStep = 0.05f;

    internal static bool TryDecode(uint value, out int offset)
    {
        offset = 0;
        if (value == 0) return true;
        if (value < OffsetRange + MinimumOffset || value >= OffsetRange) return false;
        offset = (int)value - OffsetRange;
        return true;
    }

    internal static bool TryBuildCpu(int offset, uint[] high, out uint[] arguments)
    {
        arguments = Array.Empty<uint>();
        if (offset is < MinimumOffset or > 0 || high is not { Length: 4 or 6 }) return false;

        Span<float> guardbands = stackalloc float[4];
        for (int i = 0; i < guardbands.Length; i++)
        {
            float value = BitConverter.UInt32BitsToSingle(high[i]);
            if (!float.IsFinite(value) || float.IsSubnormal(value) || value is < 0 or > MaximumGuardband)
                return false;
            if (i > 0 && value > guardbands[i - 1]) return false;
            guardbands[i] = value;
        }

        float step = (guardbands[0] - guardbands[3]) / 3f;
        if (guardbands[0] == 0 || step > MaximumStep) return false;

        float baseline = guardbands[0];
        float adjustment = offset * 3f / 1000f;
        for (int index = guardbands.Length - 1; index >= 0; index--)
        {
            baseline += step;
            if (baseline > MaximumGuardband) return false;
            float weight = (guardbands.Length - index) / (float)guardbands.Length;
            float margin = baseline + adjustment * weight;
            guardbands[index] = index switch
            {
                3 => Math.Max(margin, 0.030f),
                2 => Math.Max(margin, 0.020f),
                _ => margin
            };
            if (guardbands[index] < 0) return false;
        }

        arguments = new uint[6];
        for (int i = 0; i < guardbands.Length; i++)
            arguments[i] = BitConverter.SingleToUInt32Bits(guardbands[i]);
        return true;
    }

    internal static bool TryBuildGpu(int offset, out uint argument)
    {
        argument = 0;
        if (offset is < MinimumOffset or > 0) return false;
        double voltage = 1.0 - Math.Pow(Math.Abs(offset) / 50.0, 1.7) * 0.400;
        argument = (uint)Math.Round(Math.Clamp(voltage, 0.60, 1.25) * 4000);
        return true;
    }
}
