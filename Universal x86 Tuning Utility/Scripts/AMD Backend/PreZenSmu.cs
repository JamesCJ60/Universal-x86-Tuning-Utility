using System;
using System.IO;
using System.Runtime.Intrinsics.X86;
using System.Threading;

namespace Universal_x86_Tuning_Utility.Scripts.AMD_Backend;

internal sealed class PreZenSmu : IDisposable
{
    private const string PciMutexName = @"Global\Access_PCI";
    private static readonly long[] SmuTemperature = { 0xD8200CA4 };
    private static readonly long[] NorthbridgeTemperature = { 0, 0xA4 };
    private AMDPawnIo? _temperatureModule;
    private Mutex? _pciMutex;
    private bool _initialised;
    private bool _disposed;

    internal static bool MatchesProcessor(AMDPawnIo module)
    {
        if (!Family.IsSmu8 || Family.CPUFamily != 0x15 || !module.IsLoaded) return false;
        int codeName = Family.FAM switch
        {
            Family.RyzenFamily.Carrizo => 39,
            Family.RyzenFamily.BristolRidge => 40,
            Family.RyzenFamily.StoneyRidge => 41,
            _ => -1
        };
        return codeName >= 0 && Read(module, "ioctl_get_code_name", Array.Empty<long>()) == codeName;
    }

    internal static string? ReadFirmwareVersion()
    {
        if (!Family.IsSmu8) return null;
        AMDPawnIo? module = null;
        try
        {
            module = OpenModule("RyzenSMU.bin");
            if (!MatchesProcessor(module)) return null;

            using var mutex = new Mutex(false, PciMutexName);
            if (ReadPci(module, mutex, "ioctl_get_smu_version", Array.Empty<long>()) is not uint version)
                return null;

            version &= 0xFFFFFF;
            if (version is 0 or 0xFFFFFF) return null;
            return FormattableString.Invariant($"{version >> 16:D2}.{(version >> 8) & 255:D2}.{version & 255:D2}");
        }
        catch (Exception error)
        {
            Serilog.Log.Debug(error, "Could not read the SMU firmware version");
            return null;
        }
        finally
        {
            module?.Close();
        }
    }

    internal int? ReadTemperature()
    {
        if (_disposed || !Family.IsPreZen || Family.CPUFamily is not (0x10 or 0x12 or 0x15 or 0x16))
            return null;

        try
        {
            if (!_initialised)
            {
                _initialised = true;
                if (HasErratum319()) return null;
                _temperatureModule = OpenModule("AMDFamily10.bin");
                if (_temperatureModule.IsLoaded) _pciMutex = new Mutex(false, PciMutexName);
            }
            if (_temperatureModule == null || _pciMutex == null) return null;

            uint? register = Family.CPUFamily == 0x15 && (Family.CPUModel & 0xF0) is 0x60 or 0x70
                ? ReadPci(_temperatureModule, _pciMutex, "ioctl_read_smu", SmuTemperature)
                : ReadPci(_temperatureModule, _pciMutex, "ioctl_read_miscctl", NorthbridgeTemperature);
            if (register is not uint value) return null;

            double temperature = (value >> 21) * 0.125;
            if ((value & 0x30000) == 0x30000) temperature -= 49;
            return temperature is >= 1 and <= 125 ? (int)Math.Round(temperature) : null;
        }
        catch (Exception error)
        {
            Serilog.Log.Debug(error, "Could not read the AMD processor temperature");
            return null;
        }
    }

    private static bool HasErratum319()
    {
        if (Family.CPUFamily != 0x10) return false;
        if (!X86Base.IsSupported) return true;
        uint package = (uint)X86Base.CpuId(unchecked((int)0x80000001), 0).Ebx >> 28;
        return package == 0 || package == 1 &&
            (Family.CPUModel < 4 || Family.CPUModel == 4 && Family.CPUStepping <= 2);
    }

    private static AMDPawnIo OpenModule(string fileName) =>
        AMDPawnIo.LoadModuleFromFile(Path.Combine(AppContext.BaseDirectory, "Assets", "AMD", "PawnIO", fileName));

    private static uint? ReadPci(AMDPawnIo module, Mutex mutex, string name, long[] input)
    {
        bool acquired;
        try { acquired = mutex.WaitOne(50); }
        catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) return null;

        try { return Read(module, name, input); }
        finally { mutex.ReleaseMutex(); }
    }

    private static uint? Read(AMDPawnIo module, string name, long[] input)
    {
        var output = new long[1];
        int result = module.ExecuteHr(name, input, (uint)input.Length, output, 1, out uint count);
        return result == 0 && count == 1 && output[0] is >= 0 and < uint.MaxValue ? (uint)output[0] : null;
    }

    internal void Close()
    {
        _temperatureModule?.Close();
        _temperatureModule = null;
        _pciMutex?.Dispose();
        _pciMutex = null;
        _initialised = false;
    }

    public void Dispose()
    {
        _disposed = true;
        Close();
    }
}
