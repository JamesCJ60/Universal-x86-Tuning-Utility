using System;
using System.Runtime.InteropServices;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class PreZenProcessorMonitor
{
    private readonly uint _processorCount = GetActiveProcessorCount(ushort.MaxValue);
    private ProcessorPower[]? _processors;
    private long _idle, _total;
    private bool _hasClocks;

    internal int Temperature { get; private set; }
    internal double? Usage { get; private set; }
    internal double ClockMhz { get; private set; }

    internal void Update(int temperature, double? usage, double clock)
    {
        Temperature = temperature;
        if (usage is >= 0 and <= 100)
        {
            Usage = usage;
            _total = 0;
        }
        else Usage = ReadUsage();

        _hasClocks = false;
        ClockMhz = double.IsFinite(clock) && clock > 0 ? clock : ReadClocks();
    }

    private double? ReadUsage()
    {
        if (_processorCount is 0 or > 64 || !GetSystemTimes(out var idle, out var kernel, out var user))
        {
            _total = 0;
            return null;
        }
        long elapsed = kernel + user - _total;
        long inactive = idle - _idle;
        bool valid = _total > 0 && elapsed > 0 && inactive >= 0 && inactive <= elapsed;
        _total = kernel + user;
        _idle = idle;
        return valid ? 100d * (elapsed - inactive) / elapsed : null;
    }

    private double ReadClocks()
    {
        const int processorInformation = 11;
        if (_processorCount == 0) return 0;
        _processors ??= new ProcessorPower[_processorCount];
        int size = _processors.Length * Marshal.SizeOf<ProcessorPower>();
        if (CallNtPowerInformation(processorInformation, IntPtr.Zero, 0, _processors, size) != 0) return 0;
        _hasClocks = true;
        double sum = 0;
        int count = 0;
        foreach (var processor in _processors)
        {
            if (processor.CurrentMhz == 0) continue;
            sum += processor.CurrentMhz;
            count++;
        }
        return count > 0 ? sum / count : 0;
    }

    internal float CoreClock(string name)
    {
        if (!_hasClocks || _processors == null || !name.StartsWith("Core #", StringComparison.OrdinalIgnoreCase) ||
            !int.TryParse(name.AsSpan(6), out int core) || core < 1 || core > _processors.Length) return 0;
        foreach (var processor in _processors)
            if (processor.Number == core - 1) return processor.CurrentMhz;
        return 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPower
    {
        public uint Number, MaximumMhz, CurrentMhz, LimitMhz, MaximumIdleState, CurrentIdleState;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort group);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("powrprof.dll")]
    private static extern int CallNtPowerInformation(int level, IntPtr input, int inputSize,
        [Out] ProcessorPower[] processors, int outputSize);
}
