using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Threading.Tasks;
using LibreHardwareMonitor.Hardware;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.Adaptive;
using Universal_x86_Tuning_Utility.Scripts.GPUs.AMD;
using Universal_x86_Tuning_Utility.Scripts.Misc;
using Universal_x86_Tuning_Utility.Services.Performance;

namespace Universal_x86_Tuning_Utility.Services;

public sealed record AdaptiveReadings(int CpuTemperature, int CpuLoad, int CpuClock, int CpuPower, int GpuLoad, int GpuClock, int GpuMemoryClock)
{
    public int GpuTemperature { get; init; }
    public double GpuUsage { get; init; } = double.NaN;
    public string GpuName { get; init; } = "";
    public bool OnAc { get; init; }
    public long SampledAt { get; init; }
    internal bool IncludesGpuTuning { get; init; } = true;
    internal bool HasCpuSample => CpuTemperature > 0 && CpuLoad is >= 0 and <= 100;
}

public interface IAdaptiveSensorService
{
    Task OpenAsync();
    void Close();
    Task<AdaptiveReadings> ReadAsync(bool fpsBased = false, bool includeGpuTuning = true, bool fpsGpu = false);
    Task<string> FindRunningGameAsync();
}

public sealed class AdaptiveSensorService : IAdaptiveSensorService
{
    private readonly IGraphicsHardwareService _graphics;
    private readonly IHardwareMonitoringService _hardware;
    private readonly IFpsMonitoringService _fps;
    private IDisposable? _gpuLease;
    private long _retryGpuAfter;
    private int? _radeonCount;
    private string[] _coreClocks = { "Core #1" };
    public AdaptiveSensorService(IGraphicsHardwareService graphics, IHardwareMonitoringService hardware, IFpsMonitoringService fps)
    {
        _graphics = graphics;
        _hardware = hardware;
        _fps = fps;
    }

    public Task OpenAsync() => Task.Run(() =>
    {
        using var query = new ManagementObjectSearcher("SELECT NumberOfCores FROM Win32_Processor");
        using var cpus = query.Get();
        int cores = Math.Max(1, cpus.Cast<ManagementObject>().Sum(cpu => Convert.ToInt32(cpu["NumberOfCores"])));
        _coreClocks = Enumerable.Range(1, cores).Select(core => $"Core #{core}").ToArray();
        GetSensor.OpenSensor();
    });

    public void Close()
    {
        ReleaseGpu();
        _retryGpuAfter = 0;
        ResetGameMatch(null);
        GetSensor.CloseSensor();
    }

    private void ReleaseGpu()
    {
        try { _gpuLease?.Dispose(); }
        catch (Exception error) { Serilog.Log.Debug(error, "Could not release adaptive GPU sensors"); }
        _gpuLease = null;
        _radeonCount = null;
    }

    private HardwareMetricsSnapshot? ReadGraphics(bool trackPower, bool tuneGpu,
        out (string Name, int Load, int Clock, int MemoryClock, int Temperature)? integrated)
    {
        integrated = null;
        if (!trackPower && !tuneGpu)
        {
            ReleaseGpu();
            return null;
        }
        if (Environment.TickCount64 < _retryGpuAfter) return null;
        try
        {
            _gpuLease ??= _hardware.Acquire(HardwareMonitoringCategory.Gpu);
            var snapshot = _hardware.ReadSnapshot();
            if (tuneGpu) integrated = _hardware.ReadIntegratedRadeon();
            return snapshot;
        }
        catch (Exception error)
        {
            Serilog.Log.Debug(error, "Adaptive GPU readings unavailable");
            _retryGpuAfter = Environment.TickCount64 + 30000;
            ReleaseGpu();
            return null;
        }
    }

    private int ReadCpu(SensorType type, string name) => (int)_hardware.ReadSensor(HardwareType.Cpu, type, name);

    public Task<AdaptiveReadings> ReadAsync(bool fpsBased = false, bool includeGpuTuning = true, bool fpsGpu = false) => Task.Run(() =>
    {
        includeGpuTuning &= Family.IsZen && Family.TYPE == Family.ProcessorType.Amd_Apu;
        fpsBased = Family.SupportsPowerLimits && (fpsBased || fpsGpu && includeGpuTuning);
        var graphics = ReadGraphics(fpsBased, includeGpuTuning, out var integrated);
        var temperature = ReadCpu(SensorType.Temperature, Family.TYPE == Family.ProcessorType.Intel ? "Package" : "Tctl");
        if (temperature <= 0)
            temperature = ReadCpu(SensorType.Temperature, "Core");
        var load = ReadCpu(SensorType.Load, "Total");
        int clock = 0, power = graphics?.CpuPowerWatts ?? 0, gpuLoad = 0, gpuClock = 0, memoryClock = 0;
        if (integrated == null) includeGpuTuning = false;
        if ((fpsBased || includeGpuTuning) && power <= 0) power = ReadCpu(SensorType.Power, "Package");
        if (includeGpuTuning)
        {
            foreach (var name in _coreClocks)
                clock += ReadCpu(SensorType.Clock, name);
            clock /= _coreClocks.Length;
            try
            {
                _radeonCount ??= _graphics.CountRadeonGpus();
                if (_radeonCount == 1)
                {
                    gpuLoad = ADLXBackend.GetGPUMetrics(0, 7);
                    gpuClock = ADLXBackend.GetGPUMetrics(0, 0);
                    memoryClock = ADLXBackend.GetGPUMetrics(0, 1);
                }
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or ManagementException)
            {
                _radeonCount = 0;
                Serilog.Log.Debug(error, "Adaptive Radeon readings unavailable");
            }
            if (integrated is { } gpu)
            {
                if (gpuClock <= 0 || gpuLoad is < 0 or > 100)
                {
                    gpuLoad = gpu.Load;
                    gpuClock = gpu.Clock;
                }
                if (memoryClock <= 0) memoryClock = gpu.MemoryClock;
                if (graphics is { HasDedicatedGpu: true, GpuUsage: >= 50 } && gpuLoad < 55)
                    includeGpuTuning = false;
            }
        }
        return new AdaptiveReadings(temperature, load, clock, power, gpuLoad, gpuClock, memoryClock)
        {
            IncludesGpuTuning = includeGpuTuning,
            GpuTemperature = Math.Max(fpsBased ? graphics?.GpuTemperature ?? 0 : 0, integrated?.Temperature ?? 0),
            GpuUsage = graphics?.HasGpuUsage == true ? graphics.GpuUsage : double.NaN,
            GpuName = integrated?.Name ?? graphics?.GpuName ?? "",
            OnAc = graphics?.OnAc ?? (fpsBased && System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online),
            SampledAt = Environment.TickCount64
        };
    });

    private DateTime _presetWriteTime;
    private string? _presetPath;
    private HashSet<string> _excluded = new(StringComparer.Ordinal);
    private IReadOnlyList<Game_Manager.GameLauncherItem>? _library;
    private string? _foregroundFile, _foregroundGame;
    private string _runningGame = "Default";
    private long _nextScan;

    private void ResetGameMatch(IReadOnlyList<Game_Manager.GameLauncherItem>? library)
    {
        _library = library;
        _foregroundFile = _foregroundGame = null;
        _nextScan = 0;
    }

    public Task<string> FindRunningGameAsync() => Task.Run(() =>
    {
        var library = Game_Manager.installedGames;
        var path = Path.Combine(Settings.Default.Path, "adaptivePresets.json");
        var modified = File.GetLastWriteTimeUtc(path);
        if (_presetWriteTime != modified || _presetPath != path)
        {
            var presets = new AdaptivePresetManager(path);
            _excluded = presets.GetPresetNames().Where(name => presets.GetPreset(name)?.isAutoSwitch == false)
                .ToHashSet(StringComparer.Ordinal);
            _presetPath = path;
            _presetWriteTime = modified;
            ResetGameMatch(library);
        }
        else if (!ReferenceEquals(_library, library)) ResetGameMatch(library);

        var frame = _fps.Latest;
        if (frame.IsRecent && AdaptivePowerSession.HasFrames(frame) && Path.IsPathFullyQualified(frame.ExecutablePath))
        {
            if (!string.Equals(_foregroundFile, frame.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            {
                var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { frame.ExecutablePath };
                _foregroundGame = MatchGame(Game_Manager.AdaptiveGames, active, _excluded);
                _foregroundFile = frame.ExecutablePath;
            }
            if (_foregroundGame != null)
            {
                _nextScan = 0;
                return _foregroundGame;
            }
        }

        if (Environment.TickCount64 < _nextScan) return _runningGame;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.MainModule?.FileName is string file) files.Add(file);
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { }
            }
        }
        _runningGame = MatchGame(Game_Manager.AdaptiveGames, files, _excluded) ?? "Default";
        _nextScan = Environment.TickCount64 + 1000;
        return _runningGame;
    });

    private static string? MatchGame(IEnumerable<Game_Manager.GameLauncherItem> games, IReadOnlySet<string> files, IReadOnlySet<string> excluded)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            names.Add(Path.GetFileNameWithoutExtension(file));
            var folder = Path.GetDirectoryName(file);
            while (!string.IsNullOrEmpty(folder) && directories.Add(folder))
                folder = Path.GetDirectoryName(folder);
        }

        string? directoryMatch = null;
        string? nameMatch = null;
        foreach (var game in games)
        {
            if (excluded.Contains(game.gameName)) continue;
            if (!string.IsNullOrEmpty(game.exe) && Path.IsPathFullyQualified(game.exe))
            {
                if (files.Contains(game.exe)) return game.gameName;
                continue;
            }

            var path = game.path ?? "";
            if (Path.IsPathFullyQualified(path))
            {
                var folder = Path.TrimEndingDirectorySeparator(path.Replace('/', Path.DirectorySeparatorChar));
                if (directories.Contains(folder) || files.Contains(folder)) directoryMatch ??= game.gameName;
            }

            var executable = !string.IsNullOrWhiteSpace(game.exe) ? game.exe :
                !Path.IsPathFullyQualified(path) ? path : "";
            if (executable.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                executable = Path.GetFileNameWithoutExtension(executable);
            if (executable.Length > 0 && names.Contains(executable)) nameMatch ??= game.gameName;
        }
        return directoryMatch ?? nameMatch;
    }
}
