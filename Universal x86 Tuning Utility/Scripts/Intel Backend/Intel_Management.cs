using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Universal_x86_Tuning_Utility.Scripts.Intel_Backend;

public static class Intel_Management
{
    private static readonly object Sync = new();
    private static IntelPawnIO? device;
    private static IntelPawnIo? module;

    public static void Deinitialize()
    {
        lock (Sync)
        {
            device?.Dispose();
            module?.Dispose();
            device = null;
            module = null;
        }
    }

    private static IntelPawnIO GetDevice()
    {
        if (device?.IsLoaded == true) return device;
        if (Family.TYPE != Family.ProcessorType.Intel)
            throw new NotSupportedException("Intel tuning requires an Intel processor.");
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Intel", "PawnIO", "IntelMSR.bin");
        var loaded = IntelPawnIo.LoadModuleFromFile(path);
        if (!loaded.IsLoaded)
        {
            loaded.Dispose();
            throw new InvalidOperationException("PawnIO could not load the signed Intel MSR module. Check that PawnIO is installed and accessible.");
        }

        var candidate = new IntelPawnIO(loaded);
        try
        {
            candidate.Open();
            module = loaded;
            device = candidate;
            return candidate;
        }
        catch
        {
            candidate.Dispose();
            loaded.Dispose();
            throw;
        }
    }

    private static T Access<T>(Func<IntelRegisterTuning, T> operation)
    {
        lock (Sync)
        {
            var pawn = GetDevice();
            return pawn.WithMsrLock(() => operation(new IntelRegisterTuning(pawn.ReadMsr, pawn.WriteMsr)));
        }
    }

    internal static IReadOnlyList<IntelVfPoint> ReadVfPoints(bool ring)
    {
        if (!IntelTuningCommands.SupportsCurve(Family.CPUModel))
            throw new NotSupportedException("This Intel processor model is not supported for V/F point tuning.");
        return Access(registers => registers.ReadPoints(ring ? (byte)2 : (byte)0));
    }

    internal static int[] ReadClockRatios() => Access(registers => registers.ReadRatios(0x1AD));

    internal static bool HasUncoreRatios() => Access(registers => registers.HasUncoreRatios());

    internal static bool HasGraphicsRatio() => Access(registers => registers.HasGraphicsRatio());

    internal static bool HasPlatformControl(string name)
    {
        if (!IntelTuningCommands.IsAvailable(name, Family.CPUModel)) return false;
        return name switch
        {
            "intel-tcc-offset" => Access(registers => registers.HasWritableTemperatureOffset()),
            "intel-vr-current" => Access(registers => registers.HasWritableLegacyVrCurrent()),
            "intel-prefetch-disable" => Access(registers =>
            {
                VisitPrefetchCores(registers.ReadPrefetchControl, firstOnly: true);
                return true;
            }),
            _ => false
        };
    }

    internal static int[] ReadEfficientClockRatios() =>
        IntelTuningCommands.SupportsHybridRatios(Family.CPUModel) && IsHybrid()
            ? Access(registers => registers.ReadRatios(0x650))
            : Array.Empty<int>();

    internal static void ApplyCommand(string name, string value)
    {
        if (name is "intel-bal-cpu" or "intel-bal-gpu")
            throw new NotSupportedException("Intel PP0/PP1 power balance registers are read-only in PawnIO.");
        if (name == "intel-gpu")
            throw new NotSupportedException("The legacy Intel graphics clock command is unsupported. Use an Intel graphics ratio instead.");
        if (Family.TYPE != Family.ProcessorType.Intel || !IntelTuningCommands.IsAvailable(name, Family.CPUModel))
            throw new NotSupportedException("This Intel setting is not supported on the detected processor model.");
        if (!IntelTuningCommands.IsValid(name, value))
            throw new ArgumentException($"Invalid value for --{name}.");

        Access(registers =>
        {
            switch (name)
            {
                case "intel-pl":
                    var limits = IntelTuningCommands.ParseList(value, ',');
                    registers.SetPackageLimits(limits[0], limits[^1]);
                    break;
                case "intel-pl1":
                    registers.SetPackageLimits(IntelTuningCommands.ParseInt(value), null);
                    break;
                case "intel-pl2":
                    registers.SetPackageLimits(null, IntelTuningCommands.ParseInt(value));
                    break;
                case "intel-ratio":
                    registers.SetRatios(0x1AD, IntelTuningCommands.ParseList(value, '-'));
                    break;
                case "intel-ratio-e":
                    if (!IsHybrid()) throw new NotSupportedException("No Intel hybrid architecture was detected.");
                    registers.SetRatios(0x650, IntelTuningCommands.ParseList(value, '-'));
                    break;
                case "intel-uncore":
                    var range = IntelTuningCommands.ParseList(value, ',');
                    registers.SetUncoreRatios(range[0], range[1]);
                    break;
                case "intel-tcc-offset":
                    registers.SetTemperatureOffset(IntelTuningCommands.ParseInt(value), Family.CPUModel is 0xAA or 0xAC or 0xC5 or 0xC6);
                    break;
                case "intel-vr-current":
                    registers.SetLegacyVrCurrent(IntelTuningCommands.ParseInt(value));
                    break;
                case "intel-prefetch-disable":
                    int mask = IntelTuningCommands.ParseInt(value);
                    VisitPrefetchCores(() => registers.SetPrefetchDisableMask(mask), firstOnly: false);
                    break;
                case "intel-vf-core": case "intel-vf-ring":
                    IntelTuningCommands.TryPoints(value, out var points);
                    registers.SetPoints(name == "intel-vf-ring" ? (byte)2 : (byte)0, points);
                    break;
                case "intel-gt-ratio":
                    registers.SetGraphicsRatio(IntelTuningCommands.ParseInt(value));
                    break;
                default:
                    byte domain = name switch
                    {
                        "intel-volt-cpu" => 0,
                        "intel-volt-gpu" => 1,
                        "intel-volt-cache" => 2,
                        "intel-volt-sa" => 4,
                        _ => throw new ArgumentException("Unknown Intel setting.")
                    };
                    registers.SetDomainOffset(domain, IntelTuningCommands.ParseInt(value));
                    break;
            }
            return true;
        });
    }

    private static bool IsHybrid() => X86Base.IsSupported && X86Base.CpuId(0, 0).Eax >= 0x1A &&
        (X86Base.CpuId(7, 0).Edx & (1 << 15)) != 0;

    private static void VisitPrefetchCores(Action action, bool firstOnly)
    {
        var thread = GetCurrentThread();
        ushort groups = GetActiveProcessorGroupCount();
        bool hybrid = IsHybrid();
        var handled = 0;

        for (ushort group = 0; group < groups; group++)
        {
            uint count = GetActiveProcessorCount(group);
            for (int cpu = 0; cpu < Math.Min(count, 64u); cpu++)
            {
                var target = new GroupAffinity { Group = group, Mask = (nuint)(1UL << cpu) };
                if (!SetThreadGroupAffinity(thread, in target, out var previous))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not select a logical processor for Intel prefetch tuning.");
                try
                {
                    if (hybrid && ((uint)X86Base.CpuId(0x1A, 0).Eax >> 24) != 0x40) continue;
                    action();
                    if (firstOnly) return;
                    handled++;
                }
                finally
                {
                    if (!SetThreadGroupAffinity(thread, in previous, out _))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not restore the original processor affinity.");
                }
            }
        }
        if (handled == 0) throw new NotSupportedException("No supported Intel P-cores were available for prefetch tuning.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GroupAffinity
    {
        internal nuint Mask;
        internal ushort Group;
        private ushort Reserved0, Reserved1, Reserved2;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    private static extern ushort GetActiveProcessorGroupCount();

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort group);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadGroupAffinity(IntPtr thread, in GroupAffinity affinity, out GroupAffinity previous);
}
