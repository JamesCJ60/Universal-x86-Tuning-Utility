using LibreHardwareMonitor.Hardware;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.AMD_Backend;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace Universal_x86_Tuning_Utility.Services
{
    [Flags]
    public enum HardwareMonitoringCategory
    {
        None = 0,
        Cpu = 1,
        Memory = 2,
        Gpu = 4,
        Battery = 8
    }

    public sealed record HardwareMetricsSnapshot
    {
        public int CpuTemperature { get; init; }
        public int CpuUsage { get; init; }
        internal bool HasCpuUsage { get; init; }
        public int CpuPowerWatts { get; init; }
        internal bool HasCpuPower { get; init; }
        public int CpuClockMhz { get; init; }
        internal bool HasDedicatedGpu { get; init; }
        internal string GpuName { get; init; } = "";
        internal bool HasGpuUsage { get; init; }
        internal bool OnAc { get; init; }
        public int GpuTemperature { get; init; }
        public int GpuUsage { get; init; }
        public int? GpuPowerWatts { get; init; }
        public int GpuClockMhz { get; init; }
        public double GpuMemoryUsedGb { get; init; }
        public double GpuMemoryTotalGb { get; init; }
        public double SystemMemoryUsedGb { get; init; }
        public double SystemMemoryTotalGb { get; init; }
        public bool HasBattery { get; init; }
        public int BatteryPercent { get; init; }
        public bool IsBatteryCharging { get; init; }
        public bool IsBatteryFullyCharged { get; init; }
        public double BatteryPowerWatts { get; init; }
        public int BatteryTimeRemainingMinutes { get; init; }
    }

    public interface IHardwareMonitoringService
    {
        IDisposable Acquire(HardwareMonitoringCategory categories);
        HardwareMetricsSnapshot ReadSnapshot();
        (string Name, int Load, int Clock, int MemoryClock, int Temperature)? ReadIntegratedRadeon();
        float ReadSensor(HardwareType hardwareType, SensorType sensorType, string sensorName);
    }

    public sealed class HardwareMonitoringService : IHardwareMonitoringService, IDisposable
    {
        private static readonly string[] GpuLoadNames = { "GPU Core", "Core", "D3D 3D" };
        private static readonly string[] GpuMemoryUsedNames = { "GPU Memory Used", "D3D Dedicated Memory Used" };
        private static readonly string[] GpuMemoryTotalNames = { "GPU Memory Total", "D3D Dedicated Memory Total" };
        private static readonly string[] CpuPowerNames = { "CPU Package", "Package", "CPU PPT", "Package (SMU)" };
        private static readonly string[] GpuPackageNames = { "GPU Package" };
        private static readonly string[] GpuCorePowerNames = { "GPU Core" };
        private static readonly string[] GpuPowerNames = { "GPU Board Power", "GPU Total", "GPU Package", "GPU Power", "GPU PPT", "GPU Core" };
        private static readonly string[] CpuTemperatureNames = { "CPU Package", "Core (Tctl/Tdie)", "Core (Tdie)", "Core (Tctl)", "Core Average", "Core Max", "CPU Cores" };
        private static readonly string[] CpuLoadNames = { "CPU Total", "Total" };
        private static readonly string[] GpuClockNames = { "GPU Core", "Core" };
        private static readonly string[] BatteryPowerNames = { "Charge Rate", "Discharge Rate", "Power" };
        private static readonly string[] GpuTemperatureNames = { "GPU Core", "Core", "GPU", "GPU Hot Spot", "GPU Temperature" };
        private static readonly string[] IntegratedTemperatureNames = { "GFX", "GFX (SMU)", "GPU Core (SMU)", "CPU Graphics", "GPU GT Cores", "iGPU" };

        private readonly object _sync = new();
        private readonly Dictionary<long, HardwareMonitoringCategory> _leases = new();
        private Computer? _computer;
        private HardwareMonitoringCategory _activeCategories;
        private readonly Dictionary<HardwareType, IHardware> _hardware = new();
        private readonly Dictionary<IHardware, ISensor[]> _sensors = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<int, float> _corePowers = new();
        private readonly PreZenSmu _preZenSmu = new();
        private PreZenProcessorMonitor? _preZen;
        private long _lastUpdate = -250;
        private HardwareMetricsSnapshot? _snapshot;
        private long _snapshotTime;
        private long _nextLeaseId;
        private IHardware? _preferredGpu;
        private IHardware? _integratedRadeon;
        private bool _checkedRadeon;
        private bool _hasDedicatedGpu;
        private IntPtr _adlContext;
        private int _radeonIndex = -1;
        private int _physicalCoreCount;
        private bool _disposed;

        public IDisposable Acquire(HardwareMonitoringCategory categories)
        {
            if (categories == HardwareMonitoringCategory.None)
                return EmptyLease.Instance;

            lock (_sync)
            {
                ThrowIfDisposed();
                long id = ++_nextLeaseId;
                _leases[id] = categories;
                try { ApplyRequestedCategories(); }
                catch
                {
                    _leases.Remove(id);
                    ApplyRequestedCategories();
                    throw;
                }
                return new MonitoringLease(this, id);
            }
        }

        public HardwareMetricsSnapshot ReadSnapshot()
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                if (_snapshot != null && Environment.TickCount64 - _snapshotTime < 800)
                    return _snapshot;
                UpdateHardware();

                IHardware? cpu = FindHardware(HardwareType.Cpu);
                IHardware? memory = FindHardware(HardwareType.Memory);
                IHardware? gpu = _preferredGpu;
                IHardware? battery = FindHardware(HardwareType.Battery);
                bool powerAvailable = GetSystemPowerStatus(out SystemPowerStatus powerStatus);

                double? gpuUsage = ReadAvailableValue(gpu, SensorType.Load, GpuLoadNames);
                double memoryUsed = ReadValue(memory, SensorType.Data, "Memory Used");
                double memoryAvailable = ReadValue(memory, SensorType.Data, "Memory Available");
                double gpuMemoryUsedMb = ReadFirstValue(gpu, SensorType.SmallData, GpuMemoryUsedNames);
                double gpuMemoryTotalMb = ReadFirstValue(gpu, SensorType.SmallData, GpuMemoryTotalNames);

                double? cpuUsage = _preZen == null ? ReadAvailableValue(cpu, SensorType.Load, CpuLoadNames) : _preZen.Usage;
                int? cpuPower = ReadMetric(cpu, SensorType.Power, CpuPowerNames);
                int? gpuPower;
                if (gpu?.HardwareType == HardwareType.GpuAmd && !_hasDedicatedGpu && Family.IsZen)
                {
                    cpuPower ??= ReadMetric(gpu, SensorType.Power, GpuPackageNames);
                    gpuPower = EstimateApuGraphicsPower(cpu, gpu, _physicalCoreCount) ?? ReadMetric(gpu, SensorType.Power, GpuCorePowerNames);
                }
                else
                {
                    gpuPower = ReadMetric(gpu, SensorType.Power, GpuPowerNames);
                }

                var snapshot = new HardwareMetricsSnapshot
                {
                    CpuTemperature = _preZen?.Temperature ?? ReadCpuTemperature(cpu),
                    HasCpuUsage = cpuUsage is >= 0 and <= 100,
                    CpuUsage = Round(cpuUsage ?? 0),
                    HasCpuPower = cpuPower.HasValue,
                    CpuPowerWatts = cpuPower ?? 0,
                    CpuClockMhz = Round(_preZen?.ClockMhz ?? ReadAverage(cpu, SensorType.Clock, "Core")),
                    HasDedicatedGpu = _hasDedicatedGpu,
                    GpuName = gpu?.Name ?? "",
                    HasGpuUsage = gpuUsage is >= 0 and <= 100,
                    GpuTemperature = ReadGpuTemperature(cpu, gpu),
                    GpuUsage = Round(gpuUsage ?? 0),
                    GpuPowerWatts = gpuPower,
                    GpuClockMhz = Round(ReadFirstValue(gpu, SensorType.Clock, GpuClockNames)),
                    GpuMemoryUsedGb = gpuMemoryUsedMb / 1024d,
                    GpuMemoryTotalGb = gpuMemoryTotalMb / 1024d,
                    SystemMemoryUsedGb = memoryUsed,
                    SystemMemoryTotalGb = memoryUsed + memoryAvailable,
                    OnAc = powerAvailable && powerStatus.ACLineStatus == 1,
                    HasBattery = powerAvailable && powerStatus.BatteryFlag != 128 && powerStatus.BatteryLifePercent <= 100,
                    BatteryPercent = powerStatus.BatteryLifePercent <= 100 ? powerStatus.BatteryLifePercent : 0,
                    IsBatteryCharging = (powerStatus.BatteryFlag & 8) != 0,
                    IsBatteryFullyCharged = powerStatus.BatteryLifePercent == 100 && powerStatus.ACLineStatus == 1,
                    BatteryPowerWatts = Math.Abs(ReadFirstValue(battery, SensorType.Power, BatteryPowerNames)),
                    BatteryTimeRemainingMinutes = powerStatus.BatteryLifeTime > 0 ? powerStatus.BatteryLifeTime / 60 : 0
                };
                if (_computer != null)
                {
                    _snapshotTime = Environment.TickCount64;
                    _snapshot = snapshot;
                }
                return snapshot;
            }
        }

        private int ReadCpuTemperature(IHardware? cpu)
        {
            int temperature = ReadMetric(cpu, SensorType.Temperature, CpuTemperatureNames)
                ?? Round(ReadValue(cpu, SensorType.Temperature, "Core"));
            if (temperature > 0 || _preZen == null) return temperature;
            return _preZenSmu.ReadTemperature() ?? 0;
        }

        public (string Name, int Load, int Clock, int MemoryClock, int Temperature)? ReadIntegratedRadeon()
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                if (_computer?.IsGpuEnabled != true || !Family.IsZen || Family.TYPE != Family.ProcessorType.Amd_Apu) return null;
                if (!_checkedRadeon)
                {
                    _integratedRadeon = !_hasDedicatedGpu && _preferredGpu?.HardwareType == HardwareType.GpuAmd
                        ? _preferredGpu
                        : _computer.Hardware.FirstOrDefault(gpu => gpu.HardwareType == HardwareType.GpuAmd && !IsDedicatedRadeon(gpu));
                    _checkedRadeon = true;
                }
                if (_integratedRadeon is not { } gpu) return null;
                UpdateHardware();
                return (gpu.Name, Round(ReadAvailableValue(gpu, SensorType.Load, GpuLoadNames) ?? -1),
                    Round(ReadFirstValue(gpu, SensorType.Clock, GpuClockNames)),
                    Round(ReadValue(gpu, SensorType.Clock, "Memory")), ReadMetric(gpu, SensorType.Temperature, GpuTemperatureNames) ?? 0);
            }
        }

        public float ReadSensor(HardwareType hardwareType, SensorType sensorType, string sensorName)
        {
            lock (_sync)
            {
                ThrowIfDisposed();
                UpdateHardware();
                var hardware = FindHardware(hardwareType);
                if (_preZen != null && hardwareType == HardwareType.Cpu)
                {
                    if (sensorType == SensorType.Temperature && sensorName is "Tctl" or "Core" or "Package")
                        return _preZen.Temperature;
                    if (sensorType == SensorType.Load && sensorName is "Total" or "CPU Total")
                        return (float)(_preZen.Usage ?? 0);
                    if (sensorType == SensorType.Clock && _preZen.CoreClock(sensorName) is > 0 and var clock)
                        return clock;
                }
                return (float)ReadValue(hardware, sensorType, sensorName);
            }
        }

        private void Release(long id)
        {
            lock (_sync)
            {
                if (_disposed || !_leases.Remove(id))
                    return;

                ApplyRequestedCategories();
            }
        }

        private void ApplyRequestedCategories()
        {
            HardwareMonitoringCategory requested = HardwareMonitoringCategory.None;
            foreach (HardwareMonitoringCategory lease in _leases.Values)
                requested |= lease;

            bool monitorApu = requested.HasFlag(HardwareMonitoringCategory.Gpu) && Family.IsZen && Family.TYPE == Family.ProcessorType.Amd_Apu;
            if (monitorApu)
                requested |= HardwareMonitoringCategory.Cpu;

            if (requested == _activeCategories)
                return;

            CloseRadeonMonitoring();
            _preZenSmu.Close();
            _preZen = null;
            _computer?.Close();
            _computer = null;
            _preferredGpu = null;
            _integratedRadeon = null;
            _checkedRadeon = false;
            _hasDedicatedGpu = false;
            _physicalCoreCount = 0;
            _snapshot = null;
            _activeCategories = requested;
            _lastUpdate = -250;
            _hardware.Clear();
            _sensors.Clear();

            if (requested == HardwareMonitoringCategory.None)
                return;

            _computer = new Computer
            {
                IsCpuEnabled = requested.HasFlag(HardwareMonitoringCategory.Cpu),
                IsMemoryEnabled = requested.HasFlag(HardwareMonitoringCategory.Memory),
                IsGpuEnabled = requested.HasFlag(HardwareMonitoringCategory.Gpu),
                IsBatteryEnabled = requested.HasFlag(HardwareMonitoringCategory.Battery)
            };
            _computer.Open();
            if (Family.IsPreZen && _computer.IsCpuEnabled) _preZen = new PreZenProcessorMonitor();
            (_preferredGpu, _hasDedicatedGpu) = FindPreferredGpu();
            if (_hasDedicatedGpu || _preferredGpu?.HardwareType != HardwareType.GpuAmd)
                CloseRadeonMonitoring();
            else
            {
                _radeonIndex = RadeonIndex(_preferredGpu);
                if (_computer.IsCpuEnabled && Family.IsZen) _physicalCoreCount = ReadPhysicalCoreCount();
            }
        }

        private void UpdateHardware()
        {
            if (_computer is null || Environment.TickCount64 - _lastUpdate < 250)
                return;

            _hardware.Clear();
            _sensors.Clear();
            foreach (IHardware hardware in _computer.Hardware)
            {
                UpdateHardwareTree(hardware);
                _hardware.TryAdd(hardware.HardwareType, hardware);
            }
            if (_preZen != null)
            {
                var cpu = FindHardware(HardwareType.Cpu);
                _preZen.Update(ReadCpuTemperature(cpu), ReadAvailableValue(cpu, SensorType.Load, CpuLoadNames),
                    ReadAverage(cpu, SensorType.Clock, "Core"));
            }

            _lastUpdate = Environment.TickCount64;
        }

        private static void UpdateHardwareTree(IHardware hardware)
        {
            hardware.Update();
            foreach (IHardware child in hardware.SubHardware)
                UpdateHardwareTree(child);
        }

        private IHardware? FindHardware(HardwareType type) =>
            _hardware.GetValueOrDefault(type);

        private (IHardware? Gpu, bool Dedicated) FindPreferredGpu()
        {
            if (_computer?.IsGpuEnabled != true) return (null, false);
            var integratedOnly = GameDeviceSpecs.IntegratedOnly();
            var nvidia = _computer.Hardware.FirstOrDefault(hardware => hardware.HardwareType == HardwareType.GpuNvidia);
            if (nvidia != null && !integratedOnly) return (nvidia, true);

            IHardware? integrated = null;
            foreach (var gpu in _computer.Hardware)
            {
                if (gpu.HardwareType is not (HardwareType.GpuAmd or HardwareType.GpuIntel)) continue;
                bool dedicated = gpu.HardwareType == HardwareType.GpuAmd
                    ? IsDedicatedRadeon(gpu)
                    : gpu.Identifier.ToString().StartsWith("/gpu-intel/", StringComparison.Ordinal);
                if (dedicated)
                {
                    if (!integratedOnly) return (gpu, true);
                    continue;
                }
                integrated ??= gpu;
                if (integratedOnly) break;
            }
            return (integrated, false);
        }

        private bool IsDedicatedRadeon(IHardware gpu)
        {
            if (Family.TYPE == Family.ProcessorType.Intel) return true;
            return RadeonIsDiscrete(RadeonIndex(gpu)) ?? GameGpuPerformance.HasDedicatedMemory(gpu.Name);
        }

        private static int RadeonIndex(IHardware gpu)
        {
            const string prefix = "/gpu-amd/";
            var identifier = gpu.Identifier.ToString();
            return identifier.StartsWith(prefix, StringComparison.Ordinal) &&
                int.TryParse(identifier.AsSpan(prefix.Length), out int index) ? index : -1;
        }

        private bool? RadeonIsDiscrete(int index)
        {
            const int discrete = 1, integrated = 2;
            if (index < 0) return null;

            try
            {
                if (_adlContext == IntPtr.Zero)
                {
                    if (ADL2_Main_Control_Create(Allocate, 1, out var context) != 0) return null;
                    _adlContext = context;
                }
                if (ADL2_Adapter_ASICFamilyType_Get(_adlContext, index, out int types, out int valid) != 0)
                    return null;
                if ((types & valid & integrated) != 0) return false;
                if ((types & valid & discrete) != 0) return true;
                return null;
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
            catch (BadImageFormatException) { return null; }
        }

        private void CloseRadeonMonitoring()
        {
            if (_adlContext != IntPtr.Zero) ADL2_Main_Control_Destroy(_adlContext);
            _adlContext = IntPtr.Zero;
            _radeonIndex = -1;
        }

        private int ReadGpuTemperature(IHardware? cpu, IHardware? gpu)
        {
            var temperature = ReadMetric(gpu, SensorType.Temperature, GpuTemperatureNames);
            if (temperature is > 0 and < 150) return temperature.Value;
            if (gpu == null || _hasDedicatedGpu) return 0;

            if (gpu.HardwareType == HardwareType.GpuAmd && _adlContext != IntPtr.Zero && _radeonIndex >= 0)
            {
                try
                {
                    var data = new RadeonSensorData();
                    if (ADL2_New_QueryPMLogData_Get(_adlContext, _radeonIndex, ref data) == 0)
                    {
                        if (data.Graphics.Reading is int graphics) return graphics;
                        if (data.Edge.Reading is int edge) return edge;
                    }
                }
                catch (EntryPointNotFoundException) { _radeonIndex = -1; }
            }

            temperature = ReadMetric(cpu, SensorType.Temperature, IntegratedTemperatureNames);
            return temperature is > 0 and < 150 ? temperature.Value : 0;
        }

        internal static int ReadPhysicalCoreCount()
        {
            const int processorCore = 0;
            uint bytes = 0;
            GetLogicalProcessorInformationEx(processorCore, IntPtr.Zero, ref bytes);
            if (bytes == 0)
                return 0;

            IntPtr buffer = Marshal.AllocHGlobal(checked((int)bytes));
            try
            {
                if (!GetLogicalProcessorInformationEx(processorCore, buffer, ref bytes))
                    return 0;

                int count = 0;
                for (int offset = 0; offset < bytes;)
                {
                    if (bytes - offset < 8)
                        return 0;
                    int size = Marshal.ReadInt32(buffer, offset + 4);
                    if (size < 8 || size > bytes - offset)
                        return 0;
                    count++;
                    offset += size;
                }
                return count;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint bytes);

        private int? EstimateApuGraphicsPower(IHardware? cpu, IHardware gpu, int coreCount)
        {
            if (cpu == null || coreCount == 0)
                return null;

            float? package = null;
            _corePowers.Clear();
            foreach (var sensor in GetSensors(cpu))
            {
                if (sensor.SensorType != SensorType.Power || sensor.Value is not float value || !float.IsFinite(value) || value < 0)
                    continue;

                string name = sensor.Name;
                if (value > 0 && name is ("Package" or "CPU Package"))
                    package = value;
                if (!name.StartsWith("Core #", StringComparison.Ordinal))
                    continue;

                var number = name.AsSpan(6);
                if (number.EndsWith(" (SMU)", StringComparison.Ordinal))
                    number = number[..^6];
                if (int.TryParse(number, out int core) && core >= 0)
                    _corePowers.TryAdd(core, value);
            }

            package ??= GetSensors(gpu).FirstOrDefault(sensor =>
                sensor.SensorType == SensorType.Power && sensor.Name == "GPU Package")?.Value;
            if (package is not float watts || !float.IsFinite(watts) || watts <= 0 ||
                _corePowers.Count != coreCount)
                return null;
            double total = 0;
            foreach (float power in _corePowers.Values) total += power;
            return Round(Math.Max(0, watts - total));
        }

        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        private delegate IntPtr AdlAllocator(int size);
        private static readonly AdlAllocator Allocate = Marshal.AllocHGlobal;

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Main_Control_Create(AdlAllocator allocate, int enumerateConnected, out IntPtr context);

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Main_Control_Destroy(IntPtr context);

        [StructLayout(LayoutKind.Sequential)]
        private struct RadeonSensor
        {
            public int Supported;
            public int Value;
            public readonly int? Reading => Supported == 1 && Value is > 0 and < 150 ? Value : null;
        }

        [StructLayout(LayoutKind.Explicit, Size = 4 + 256 * 8)]
        private struct RadeonSensorData
        {
            [FieldOffset(4 + 8 * 8)] public RadeonSensor Edge;
            [FieldOffset(4 + 28 * 8)] public RadeonSensor Graphics;
        }

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_New_QueryPMLogData_Get(IntPtr context, int adapterIndex, ref RadeonSensorData data);

        [DllImport("atiadlxx.dll", CallingConvention = CallingConvention.Cdecl)]
        private static extern int ADL2_Adapter_ASICFamilyType_Get(IntPtr context, int index, out int types, out int valid);

        private static bool IsValidReading(SensorType type, float value) =>
            float.IsFinite(value) && (type != SensorType.Temperature || Math.Round(value) is > 0 and < 150);

        private int? ReadMetric(IHardware? hardware, SensorType type, ReadOnlySpan<string> names)
        {
            if (hardware == null) return null;
            int best = names.Length;
            int? reading = null;
            foreach (var sensor in GetSensors(hardware))
            {
                if (sensor.SensorType != type || sensor.Value is not float value || value < 0 || !IsValidReading(type, value))
                    continue;
                for (int i = 0; i < best; i++)
                {
                    if (!sensor.Name.Equals(names[i], StringComparison.OrdinalIgnoreCase)) continue;
                    if (value == 0)
                    {
                        reading ??= 0;
                        break;
                    }
                    if (i == 0) return Round(value);
                    best = i;
                    reading = Round(value);
                    break;
                }
            }
            return reading;
        }

        private double ReadFirstValue(IHardware? hardware, SensorType type, ReadOnlySpan<string> names) =>
            ReadAvailableValue(hardware, type, names) ?? 0;

        private double? ReadAvailableValue(IHardware? hardware, SensorType type, ReadOnlySpan<string> names)
        {
            double? reading = null;
            foreach (string name in names)
            {
                if (TryReadValue(hardware, type, name) is not double value) continue;
                if (Math.Abs(value) > double.Epsilon) return value;
                reading = 0;
            }

            return reading;
        }

        private double ReadValue(IHardware? hardware, SensorType type, string name) =>
            TryReadValue(hardware, type, name) ?? 0;

        private double? TryReadValue(IHardware? hardware, SensorType type, string name)
        {
            if (hardware is null)
                return null;

            foreach (var sensor in GetSensors(hardware))
                if (sensor.SensorType == type && sensor.Name.Contains(name, StringComparison.OrdinalIgnoreCase) &&
                    sensor.Value is float value && IsValidReading(type, value)) return value;
            return null;
        }

        private double ReadAverage(IHardware? hardware, SensorType type, string name)
        {
            if (hardware is null)
                return 0;

            double sum = 0;
            int count = 0;
            foreach (var sensor in GetSensors(hardware))
            {
                if (sensor.SensorType != type || !sensor.Name.Contains(name, StringComparison.OrdinalIgnoreCase) ||
                    sensor.Value is not float value) continue;
                sum += value;
                count++;
            }
            return count == 0 ? 0 : (float)(sum / count);
        }

        private ISensor[] GetSensors(IHardware hardware)
        {
            if (_sensors.TryGetValue(hardware, out var sensors)) return sensors;

            sensors = hardware.Sensors;
            var children = hardware.SubHardware;
            if (children.Length != 0)
            {
                var all = new List<ISensor>(sensors);
                foreach (var child in children) all.AddRange(GetSensors(child));
                sensors = all.ToArray();
            }
            _sensors.Add(hardware, sensors);
            return sensors;
        }

        private static int Round(double value) => (int)Math.Round(value);

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(HardwareMonitoringService));
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                    return;

                CloseRadeonMonitoring();
                _preZenSmu.Dispose();
                _preZen = null;
                _computer?.Close();
                _computer = null;
                _preferredGpu = null;
                _integratedRadeon = null;
                _snapshot = null;
                _hardware.Clear();
                _sensors.Clear();
                _leases.Clear();
                _disposed = true;
            }
        }

        private sealed class MonitoringLease : IDisposable
        {
            private HardwareMonitoringService? _owner;
            private readonly long _id;

            public MonitoringLease(HardwareMonitoringService owner, long id)
            {
                _owner = owner;
                _id = id;
            }

            public void Dispose() => System.Threading.Interlocked.Exchange(ref _owner, null)?.Release(_id);
        }

        private sealed class EmptyLease : IDisposable
        {
            public static EmptyLease Instance { get; } = new();
            public void Dispose() { }
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

        [StructLayout(LayoutKind.Sequential)]
        private struct SystemPowerStatus
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public int BatteryLifeTime;
            public int BatteryFullLifeTime;
        }
    }
}
