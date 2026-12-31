using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.ComponentModel;

namespace Universal_x86_Tuning_Utility.Services
{
    public class AdaptivePreset
    {
        public int Temp { get; set; }
        public int Power { get; set; }
        public bool IsFpsBased { get; set; }
        public bool IsGpuFpsBased { get; set; }
        public int TargetFps { get; set; } = 60;
        public int MinPowerLimit { get; set; } = 8;
        public int CO { get; set; }
        public int minGFX { get; set; }
        public int MaxGFX { get; set; }
        public int minCPU { get; set; }
        public bool isCO { get; set; }
        public bool isGFX { get; set; }

        public int rsr { get; set; }
        public int boost { get; set; }
        public int imageSharp { get; set; }

        public bool isRadeonGraphics { get; set; }
        public bool isAntiLag { get; set; }
        public bool isRSR { get; set; }
        public bool isBoost { get; set; }
        public bool isImageSharp { get; set; }
        public bool isSync { get; set; }

        public bool isNVIDIA { get; set; }
        public int nvMaxCoreClk { get; set; } = 4000;
        public int nvCoreClk { get; set; }
        public int nvMemClk { get; set; }

        public int asusPowerProfile { get; set; }

        public int windowsBoostMode { get; set; }
        public bool isWindowsMinState { get; set; }
        public int windowsMinState { get; set; } = 5;
        public bool isWindowsMaxState { get; set; }
        public int windowsMaxState { get; set; } = 100;
        public bool isWindowsMaxFrequency { get; set; }
        public int windowsMaxFrequency { get; set; } = 5000;
        public bool isWindowsEpp { get; set; }
        public int windowsEpp { get; set; } = 50;
        public bool isWindowsCoreParking { get; set; }
        public int windowsCoreParking { get; set; } = 100;
        public bool isWindowsMaxUnparkedCores { get; set; }
        public int windowsMaxUnparkedCores { get; set; } = 100;

        public SuperResolutionOptions SuperResolution { get; set; } = new();
        [JsonProperty("isMag")]
        public bool SuperResolutionEnabled { get; set; }
        public bool isVsync { get; set; }
        public bool isRecap { get; set; }
        public int Sharpness { get; set; }
        public int ResScaleIndex { get; set; }

        [DefaultValue(true)]
        [JsonProperty(DefaultValueHandling = DefaultValueHandling.Populate)]
        public bool isAutoSwitch { get; set; }

        internal AdaptivePreset Copy()
        {
            var preset = (AdaptivePreset)MemberwiseClone();
            preset.SuperResolution = (SuperResolution ?? new()) with { };
            return preset;
        }
    }

    public class AdaptivePresetManager
    {
        private readonly PresetFile<AdaptivePreset> _file;

        public AdaptivePresetManager(string filePath) => _file = new(filePath);

        public IEnumerable<string> GetPresetNames() => _file.Names;

        public AdaptivePreset? GetPreset(string presetName) => _file.Get(presetName);

        public void SavePreset(string name, AdaptivePreset preset) => _file.Save(name, preset);

        public void DeletePreset(string name) => _file.Delete(name);

        internal void EnsurePresets(IEnumerable<string> names, AdaptivePreset hardwareDefaults)
        {
            _file.Update(presets =>
            {
                var defaults = presets.GetValueOrDefault("Default") ?? hardwareDefaults;
                bool changed = false;
                foreach (var name in names)
                {
                    if (presets.GetValueOrDefault(name) != null) continue;
                    presets[name] = defaults.Copy();
                    changed = true;
                }
                return changed;
            });
        }
    }
}
