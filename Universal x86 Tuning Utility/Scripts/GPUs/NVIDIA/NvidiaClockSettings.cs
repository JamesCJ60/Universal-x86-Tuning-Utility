using System;
using System.Globalization;

namespace Universal_x86_Tuning_Utility.Scripts.GPUs.NVIDIA;

internal readonly record struct NvidiaClockSettings(int? Maximum, int CoreOffset, int MemoryOffset, int? PowerWatts)
{
    internal static bool TryParse(ReadOnlySpan<char> value, out NvidiaClockSettings settings)
    {
        settings = default;
        Span<int> fields = stackalloc int[4];
        int count = 0;
        while (!value.IsEmpty)
        {
            int end = value[1..].IndexOf('-') + 1;
            if (end == 0) end = value.Length;
            if (count == fields.Length || !int.TryParse(value[..end], NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out fields[count])) return false;
            count++;
            if (end == value.Length) break;
            value = value[(end + 1)..];
            if (value.IsEmpty) return false;
        }

        if (count < 2 || count == 4 && fields[3] < 0) return false;
        if (count >= 3 && fields[0] != 0 && fields[0] is < NvTuning.MinClockLimit or > NvTuning.MaxClockLimit)
            return false;

        int core = fields[count == 2 ? 0 : 1];
        int memory = fields[count == 2 ? 1 : 2];
        if (core is < NvTuning.MinCoreOffset or > NvTuning.MaxCoreOffset ||
            memory is < NvTuning.MinMemoryOffset or > NvTuning.MaxMemoryOffset) return false;

        settings = new(count == 2 ? null : fields[0], core, memory, count == 4 ? fields[3] : null);
        return true;
    }
}
