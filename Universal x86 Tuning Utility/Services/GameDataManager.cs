using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;

namespace Universal_x86_Tuning_Utility.Services
{
    public readonly record struct GameAverage(double Value, long Samples)
    {
        internal GameAverage Add(double? sample) => sample is > 0 and < 10000
            ? new(Value + (sample.Value - Value) / (Samples + 1), Samples + 1)
            : this;
    }

    public readonly record struct GameHardwareAverages(
        GameAverage CpuPower, GameAverage CpuTemperature, GameAverage GpuPower, GameAverage GpuTemperature, bool HasDedicatedGpu)
    {
        internal GameHardwareAverages Add(HardwareMetricsSnapshot sample)
        {
            bool gpuDetected = sample.HasDedicatedGpu || !string.IsNullOrWhiteSpace(sample.GpuName) ||
                sample.GpuPowerWatts is > 0 || sample.GpuTemperature > 0;
            bool dedicated = gpuDetected ? sample.HasDedicatedGpu : HasDedicatedGpu;
            bool sameGpuType = HasDedicatedGpu == dedicated;
            return new(CpuPower.Add(sample.CpuPowerWatts), CpuTemperature.Add(sample.CpuTemperature),
                (sameGpuType ? GpuPower : default).Add(sample.GpuPowerWatts),
                (sameGpuType ? GpuTemperature : default).Add(sample.GpuTemperature), dedicated);
        }
    }

    public class GameData
    {
        public string fpsData { get; set; } = "No Data";
        public string fpsAvData { get; set; } = "";
        public string msData { get; set; } = "No Data";
        public string msAvData { get; set; } = "";
        public long PlayedSeconds { get; set; }
        public GameHardwareAverages Hardware { get; set; }
    }

    public class GameDataManager
    {
        private static readonly object FileLock = new();
        private readonly string _filePath;
        private readonly Dictionary<string, GameData> _presets;

        public GameDataManager(string filePath)
        {
            _filePath = filePath;
            _presets = LoadPresets();
        }

        public IEnumerable<string> GetPresetNames()
        {
            return _presets.Keys;
        }

        public GameData? GetPreset(string presetName) => _presets.GetValueOrDefault(presetName);

        public void SavePreset(string name, GameData preset)
        {
            _presets[name] = preset;
            SavePresets();
        }

        public void DeletePreset(string name)
        {
            _presets.Remove(name);
            SavePresets();
        }

        private Dictionary<string, GameData> LoadPresets()
        {
            lock (FileLock)
            {
                if (!File.Exists(_filePath)) return new();
                using var file = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var reader = new StreamReader(file);
                using var json = new JsonTextReader(reader);
                var serialiser = JsonSerializer.CreateDefault();
                serialiser.CheckAdditionalContent = true;
                return serialiser.Deserialize<Dictionary<string, GameData>>(json) ?? new();
            }
        }

        private void SavePresets()
        {
            lock (FileLock)
            {
                var temporary = _filePath + ".tmp";
                using (var writer = new StreamWriter(temporary))
                using (var json = new JsonTextWriter(writer) { Formatting = Formatting.Indented })
                    JsonSerializer.CreateDefault().Serialize(json, _presets);
                File.Move(temporary, _filePath, true);
            }
        }
    }
}
