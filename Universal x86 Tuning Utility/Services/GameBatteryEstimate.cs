using System;
using System.Runtime.InteropServices;

namespace Universal_x86_Tuning_Utility.Services;

internal static class GameBatteryEstimate
{
    internal static double RemainingWattHours()
    {
        const int systemBatteryState = 5;
        if (CallNtPowerInformation(systemBatteryState, IntPtr.Zero, 0, out var state, Marshal.SizeOf<BatteryState>()) != 0 ||
            state.Present == 0 || state.MaxCapacity is 0 or uint.MaxValue || state.RemainingCapacity > state.MaxCapacity)
            return 0;
        return state.RemainingCapacity / 1000d;
    }

    internal static int Minutes(double wattHours, GameHardwareAverages averages, AppliedPowerLimits limits)
    {
        if (wattHours <= 0 || !double.IsFinite(wattHours) || averages == default) return 0;
        var cpu = averages.CpuPower.Value;
        if (limits.CpuWatts is > 0)
            cpu = cpu > 0 ? Math.Min(cpu, limits.CpuWatts.Value) : limits.CpuWatts.Value;
        if (cpu <= 0) return 0;

        var gpu = 0d;
        if (averages.HasDedicatedGpu)
        {
            gpu = averages.GpuPower.Value;
            if (gpu <= 0) return 0;
            if (limits.GpuWatts is > 0) gpu = Math.Min(gpu, limits.GpuWatts.Value);
        }
        const double usableFraction = 0.90;
        var minutes = wattHours * usableFraction * 60 / (cpu + gpu);
        return minutes is > 0 and < int.MaxValue ? Math.Max(1, (int)minutes) : 0;
    }

    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct BatteryState
    {
        [FieldOffset(1)] public byte Present;
        [FieldOffset(8)] public uint MaxCapacity;
        [FieldOffset(12)] public uint RemainingCapacity;
    }

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(int level, IntPtr input, int inputSize, out BatteryState output, int outputSize);
}
