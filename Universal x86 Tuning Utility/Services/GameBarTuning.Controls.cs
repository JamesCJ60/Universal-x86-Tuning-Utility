using System;
using System.Linq;
using System.Windows;
using RyzenSmu;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.ViewModels;

namespace Universal_x86_Tuning_Utility.Services;

internal static partial class GameBarTuning
{
    private static void CustomControls(Editor panel, CustomPresetsViewModel model)
    {
        panel.Presets("Custom Presets", model.PowerPresetOptions.Where(name => name.Length <= 512 && !name.Contains("PM -")),
            model.SelectedPresetName, allowNone: true);
        switch (Family.TYPE)
        {
            case Family.ProcessorType.Amd_Apu when Family.UsesSmu:
                panel.Group = "APU Temperature Tuning";
                if (SMUCommands.Supports("tctl-temp"))
                    panel.Limit("Temperature", "Temperature Limit (°C)", model.IsAPUTempEnabled, v => model.IsAPUTempEnabled = v,
                        model.APUTemp, 10, model.ApuTemperatureMaximum, v => model.APUTemp = v);
                if (SMUCommands.Supports("apu-skin-temp"))
                    panel.Limit("SkinTemperature", "Skin Temperature Limit (°C)", model.IsAPUSkinTempEnabled, v => model.IsAPUSkinTempEnabled = v,
                        model.APUSkinTemp, 8, 105, v => model.APUSkinTemp = v);
                panel.Group = "APU Power Tuning";
                bool supportsStapm = SMUCommands.Supports("stapm-limit");
                if (supportsStapm)
                    panel.Limit("Stapm", "STAPM Power Limit (W)", model.IsSTAPMPowEnabled, v => model.IsSTAPMPowEnabled = v,
                        model.STAPMPow, 5, model.ApuPowerMaximum, v => model.STAPMPow = v);
                if (SMUCommands.Supports("slow-limit"))
                    panel.Limit("Slow", "Slow Power Limit (W)", model.IsSlowPowEnabled, v => model.IsSlowPowEnabled = v,
                        model.SlowPow, 5, model.ApuPowerMaximum, v => model.SlowPow = v);
                if (SMUCommands.Supports("fast-limit"))
                    panel.Limit("Fast", "Fast Power Limit (W)", model.IsFastPowEnabled, v => model.IsFastPowEnabled = v,
                        model.FastPow, 5, model.ApuPowerMaximum, v => model.FastPow = v);
                if (Family.IsSmu8 && supportsStapm)
                {
                    panel.Toggle("StapmTimeEnabled", "Fast Boost Duration (s)", model.IsFastTimeEnabled,
                        v => model.IsFastTimeEnabled = v, "StapmEnabled", model.BoostDurationDescription);
                    panel.Slider("StapmTime", "Fast Boost Duration (s)", model.FastTime, model.BoostDurationMinimum,
                        model.BoostDurationMaximum, v => model.FastTime = v, "StapmTimeEnabled");
                }
                if (Family.IsSmu8 && model.AmdPowerProfileVisibility == Visibility.Visible)
                    panel.Choice("AmdBoost", "AMD Boost Profile", model.BoostIndex,
                        new[] { "Auto", "Power Saving", "Performance" }, v => model.BoostIndex = v);
                if (Family.IsZen && model.AmdApuiGPUClkVisibility == Visibility.Visible && SMUCommands.Supports("gfx-clk"))
                {
                    panel.Group = "iGPU Tuning";
                    panel.Limit("GfxClock", "iGPU Clock (MHz)", model.IsAPUiGPUClkEnabled, v => model.IsAPUiGPUClkEnabled = v,
                        model.APUiGPUClk, model.APUiGPUClkMinimum, 4000, v => model.APUiGPUClk = v, 25);
                }
                break;
            case Family.ProcessorType.Amd_Desktop_Cpu when Family.IsZen:
                panel.Group = "CPU Temperature Tuning";
                if (SMUCommands.Supports("tctl-temp"))
                    panel.Limit("Temperature", "Temperature Limit (°C)", model.IsCPUTempEnabled, v => model.IsCPUTempEnabled = v,
                        model.CPUTemp, 10, 95, v => model.CPUTemp = v);
                panel.Group = "CPU Power Tuning";
                if (SMUCommands.Supports("ppt-limit"))
                    panel.Limit("Ppt", "PPT Limit (W)", model.IsPPTEnabled, v => model.IsPPTEnabled = v,
                        model.PPT, 8, 300, v => model.PPT = v);
                break;
            case Family.ProcessorType.Intel:
                IntelControls(panel, model);
                break;
        }

        if (Family.UsesSmu && model.AmdCOVisibility == Visibility.Visible)
        {
            panel.Group = "AMD Curve Optimiser";
            if ((Family.IsSmu8 || !Settings.Default.isAutoUvCPU) && SMUCommands.Supports(Family.TYPE == Family.ProcessorType.Amd_Apu &&
                Family.FAM < Family.RyzenFamily.Renoir ? "set-coper" : "set-coall"))
                panel.Limit("AllCore", "All Core Offset", model.IsAllCOEnabled, v => model.IsAllCOEnabled = v,
                    model.AllCO, -50, model.CurveMaximum, v => model.AllCO = v);
            if ((Family.IsSmu8 || !Settings.Default.isAutoUviGPU) && SMUCommands.Supports("set-cogfx"))
                panel.Limit("GfxCurve", "iGPU Offset", model.IsGfxCOEnabled, v => model.IsGfxCOEnabled = v,
                    model.GfxCO, -50, model.CurveMaximum, v => model.GfxCO = v, toolTip: model.GfxOffsetDescription);
        }

        if (Family.IsZen) CoreOffsets(panel, model);

        if (model.NVIDIAVisibility == Visibility.Visible)
        {
            NvidiaControls(panel, model.IsNVEnabled, v => model.IsNVEnabled = v, model.NVMaxCore, v => model.NVMaxCore = v,
                model.NVCore, v => model.NVCore = v, model.NVMem, v => model.NVMem = v, -900, 4000, 5);
            if (model.NVPowerMaximum > model.NVPowerMinimum && model.NVPowerMinimum > 0)
                panel.Slider("GpuPower", "GPU Power Limit (W)", model.NVPower, model.NVPowerMinimum, model.NVPowerMaximum,
                    v => model.NVPower = v, "Nvidia");
        }

        SuperResolutionControls(panel, model, v => model.IsUXTUSREnabled = v, v => model.ResScaleIndex = v,
            v => model.Sharp = v, v => model.IsVSyncEnabled = v, v => model.IsAutoCapEnabled = v, v => model.SuperResolution = v);

        panel.Group = null;
        if (model.RefreshRateVisibility == Visibility.Visible && model.RefreshRateOptions.Count > 1)
            panel.Choice("RefreshRate", "Display Refresh Rate", model.RefreshRateIndex, model.RefreshRateOptions,
                v => model.RefreshRateIndex = v);
        if (Family.IsPreZen)
        {
            panel.Group = "Windows Processor Power";
            panel.Limit("WindowsMinState", "Minimum Processor State (%)", model.IsWindowsMinStateEnabled,
                v => model.IsWindowsMinStateEnabled = v, model.WindowsMinState, 0, 100, v => model.WindowsMinState = v);
            panel.Limit("WindowsMaxState", "Maximum Processor State (%)", model.IsWindowsMaxStateEnabled,
                v => model.IsWindowsMaxStateEnabled = v, model.WindowsMaxState, 1, 100, v => model.WindowsMaxState = v);
        }
        WindowsProcessorPower(panel, model.WindowsBoostModeIndex, v => model.WindowsBoostModeIndex = v,
            model.IsWindowsMaxFrequencyEnabled, v => model.IsWindowsMaxFrequencyEnabled = v,
            model.WindowsMaxFrequency, v => model.WindowsMaxFrequency = v,
            model.IsWindowsEppEnabled, v => model.IsWindowsEppEnabled = v, model.WindowsEpp, v => model.WindowsEpp = v);
        if (Settings.Default.isASUS && App.wmi != null)
        {
            if (model.AsusPowerVisibility == Visibility.Visible)
                AsusPower(panel, model.AsusPowerIndex, v => model.AsusPowerIndex = v);
            if (model.AsusEcoVisibility == Visibility.Visible)
                panel.Toggle("AsusEco", "ASUS iGPU Only Mode", model.IsASUSEcoEnabled, v => model.IsASUSEcoEnabled = v);
            if (model.AsusUltiVisibility == Visibility.Visible)
                panel.Toggle("AsusUltimate", "ASUS GPU Ultimate Mode", model.IsASUSUltiEnabled, v => model.IsASUSUltiEnabled = v);
        }
        panel.Controls.Add(new("Apply", "Apply current settings", "Apply"));
    }

    private static void IntelControls(Editor panel, CustomPresetsViewModel model)
    {
        panel.Group = "CPU Power Tuning";
        var powerLimit = LocalizationService.Get("Power Limit (W)");
        panel.Limit("PL1", $"PL1 · {powerLimit}", model.IsIntelPL1Enabled, v => model.IsIntelPL1Enabled = v,
            model.IntelPL1, 8, 400, v => model.IntelPL1 = v);
        panel.Limit("PL2", $"PL2 · {powerLimit}", model.IsIntelPL2Enabled, v => model.IsIntelPL2Enabled = v,
            model.IntelPL2, 8, 400, v => model.IntelPL2 = v);
        if (model.IntelPlatformFields.FirstOrDefault(f => f.Key == "intel-vr-current") is { } current)
            panel.Limit("VrCurrent", current.Label, current.IsEnabled, v => current.IsEnabled = v,
                current.Number, current.Minimum, current.Maximum, v => current.Number = v);
        if (model.IntelPlatformFields.FirstOrDefault(f => f.Key == "intel-tcc-offset") is { } tcc)
            panel.Limit("ThermalOffset", tcc.Label, tcc.IsEnabled, v => tcc.IsEnabled = v,
                tcc.Number, tcc.Minimum, tcc.Maximum, v => tcc.Number = v);
        if (model.IntelClockFields.FirstOrDefault(f => f.Key == "intel-gt-ratio") is { } graphics)
            panel.Limit("GraphicsRatio", "Integrated Graphics Ratio", graphics.IsEnabled, v => graphics.IsEnabled = v,
                graphics.Number, graphics.Minimum, graphics.Maximum, v => graphics.Number = v);

        if (model.IntelCurveVisibility == Visibility.Visible)
        {
            panel.Group = "P-core Offsets (mV)";
            foreach (var point in model.IntelCorePoints)
                panel.Limit("VfCore" + Number(point.Index), point.Label, point.IsEnabled, v => point.IsEnabled = v,
                    point.Offset, -250, 250, v => point.Offset = v);
            panel.Group = "Ring/Cache Offsets (mV)";
            foreach (var point in model.IntelRingPoints)
                panel.Limit("VfRing" + Number(point.Index), point.Label, point.IsEnabled, v => point.IsEnabled = v,
                    point.Offset, -250, 250, v => point.Offset = v);
        }

        if (model.IntelUVVisibility != Visibility.Visible) return;
        panel.Group = null;
        panel.Toggle("IntelVoltage", "Intel FIVR Tuning", model.IsIntelUVEnabled, v => model.IsIntelUVEnabled = v);
        panel.Slider("CoreOffset", "Core Offset (mV)", model.IntelCoreUV, -250, 250, v => model.IntelCoreUV = v, "IntelVoltage", 5);
        panel.Slider("CacheOffset", "Cache Offset (mV)", model.IntelCacheUV, -250, 250, v => model.IntelCacheUV = v, "IntelVoltage", 5);
        panel.Slider("GpuOffset", "iGPU Offset (mV)", model.IntelGfxUV, -250, 250, v => model.IntelGfxUV = v, "IntelVoltage", 5);
        panel.Slider("AgentOffset", "System Agent Offset (mV)", model.IntelSAUV, -250, 250, v => model.IntelSAUV = v, "IntelVoltage", 5);
    }

    private static void AdaptiveControls(Editor panel, AdaptiveViewModel model)
    {
        panel.Presets("Game preset", model.PowerPresetOptions, model.SelectedPresetName);
        panel.Controls.Add(model.IsRunning
            ? new GameBarControl("Stop", "Stop Adaptive Mode", "Stop", Enabled: model.CanStart)
            : new GameBarControl("Start", "Start Adaptive Mode", "Start", Enabled: model.CanStart));
        panel.Toggle("Automatic", "Auto switch app profile", model.IsAutoSwitchEnabled, v => model.IsAutoSwitchEnabled = v);
        if (model.CanSave && !string.IsNullOrWhiteSpace(model.SelectedPresetName) && model.SelectedPresetName != "Default")
            panel.Toggle("PresetAutoSwitch", "Auto Switch", model.IsPresetAutoSwitchEnabled, v => model.IsPresetAutoSwitchEnabled = v);
        bool supportsTbo = Family.IsZen && model.TBOiGPUVisibility == Visibility.Visible && SMUCommands.Supports("gfx-clk");
        if (model.SupportsPowerLimits)
        {
            panel.Group = "Basic Adaptive Mode Settings";
            panel.Slider("Temperature", "Maximum Temperature Limit (°C)", model.Temp, 10, model.MaximumTemperature, v => model.Temp = v);
            panel.Slider("Power", "Maximum Power Limit (W)", model.PowerLimit, model.PowerLimitMinimum, model.PowerLimitMaximum, v => model.PowerLimit = v);
            panel.Toggle("FpsBased", "FPS-based TDP", model.IsFpsBased, v => model.IsFpsBased = v);
            panel.Slider("TargetFps", "Target FPS", model.TargetFps, 10, 360, v => model.TargetFps = v, supportsTbo ? null : "FpsBased");
            panel.Slider("MinPower", "Minimum Power Limit (W)", model.MinPowerLimit, 5, model.PowerLimitMaximum, v => model.MinPowerLimit = v, "FpsBased");
            if (model.COVisibility == Visibility.Visible && (Family.IsSmu8 || !Settings.Default.isAutoUvCPU))
                panel.Limit("Curve", "Max Curve Optimiser Limit (-)", model.IsCurveEnabled, v => model.IsCurveEnabled = v,
                    model.Curve, 0, 50, v => model.Curve = v);
        }
        if (supportsTbo)
        {
            panel.Group = null;
            panel.Toggle("Tbo", "Turbo Boost Overdrive iGPU Settings", model.IsTBOiGPUEnabled, v => model.IsTBOiGPUEnabled = v);
            panel.Toggle("GpuFpsBased", "FPS-based iGPU clock", model.IsGpuFpsBased, v => model.IsGpuFpsBased = v, "Tbo",
                toolTip: "Adjusts the iGPU clock to maintain the target frame rate. Both FPS modes use the same target.");
            panel.Slider("MaxGfx", "Maximum iGPU Clock Limit (MHz)", model.MaxGfxClk, 200, 3400, v => model.MaxGfxClk = v, "Tbo", 25);
            panel.Slider("MinGfx", "Minimum iGPU Clock Limit (MHz)", model.MinGfxClk, 200, 3400, v => model.MinGfxClk = v, "Tbo", 25);
            panel.Slider("MinCpu", "Minimum CPU Clock Limit (MHz)", model.MinCpuClk, 1000, 4000, v => model.MinCpuClk = v, "Tbo", 25);
        }

        if (model.NVIDIAVisibility == Visibility.Visible)
            NvidiaControls(panel, model.IsNVEnabled, v => model.IsNVEnabled = v, model.NVMaxCore, v => model.NVMaxCore = v,
                model.NVCore, v => model.NVCore = v, model.NVMem, v => model.NVMem = v, -500, 2000, 25);

        SuperResolutionControls(panel, model, v => model.IsUXTUSREnabled = v, v => model.ResScaleIndex = v,
            v => model.Sharp = v, v => model.IsVSyncEnabled = v, v => model.IsAutoCapEnabled = v, v => model.SuperResolution = v);
        WindowsProcessorPower(panel, model.WindowsBoostModeIndex, v => model.WindowsBoostModeIndex = v,
            model.IsWindowsMaxFrequencyEnabled, v => model.IsWindowsMaxFrequencyEnabled = v,
            model.WindowsMaxFrequency, v => model.WindowsMaxFrequency = v,
            model.IsWindowsEppEnabled, v => model.IsWindowsEppEnabled = v, model.WindowsEpp, v => model.WindowsEpp = v);
        if (Settings.Default.isASUS && App.wmi != null && model.AsusPowerVisibility == Visibility.Visible)
            AsusPower(panel, model.AsusPowerIndex, v => model.AsusPowerIndex = v);
        panel.Controls.Add(new("Apply", "Save current settings", "Apply", Enabled: model.CanSave));
    }

    private static void NvidiaControls(Editor panel, bool enabled, Action<bool> toggle, double maximum, Action<int> setMaximum,
        double core, Action<int> setCore, double memory, Action<int> setMemory, int lower, int upper, int memoryStep)
    {
        panel.Group = null;
        panel.Toggle("Nvidia", "NVIDIA GPU Tuning", enabled, toggle);
        panel.Slider("MaxCore", "Frequency-Adjusted Voltage Limit (MHz)", maximum, 400, 4000, setMaximum, "Nvidia", 5);
        panel.Slider("CoreClock", "GPU Core Clock Offset (MHz)", core, lower, upper, setCore, "Nvidia", 5);
        panel.Slider("MemoryClock", "GPU Memory Clock Offset (MHz)", memory, lower, upper, setMemory, "Nvidia", memoryStep);
    }

    private static void WindowsProcessorPower(Editor panel, int boostMode, Action<int> setBoostMode,
        bool limitFrequency, Action<bool> toggleFrequency, double frequency, Action<int> setFrequency,
        bool enableEpp, Action<bool> toggleEpp, double epp, Action<int> setEpp)
    {
        panel.Group = "Windows Processor Power";
        panel.Choice("WindowsBoostMode", "Processor Boost Mode", boostMode, new[] { "System Controlled", "Disabled",
            "Enabled", "Aggressive", "Efficient Enabled", "Efficient Aggressive", "Aggressive at Guaranteed Performance",
            "Efficient Aggressive at Guaranteed Performance" }, setBoostMode);
        panel.Limit("WindowsMaxFrequency", "Maximum Processor Frequency (MHz)", limitFrequency, toggleFrequency,
            frequency, 100, 8000, setFrequency, 100);
        panel.Limit("WindowsEpp", "Energy Performance Preference (%)", enableEpp, toggleEpp, epp, 0, 100, setEpp);
        panel.Group = null;
    }

    private static void AsusPower(Editor panel, int value, Action<int> update) =>
        panel.Choice("AsusPower", "ASUS Power Profile", value, new[] { "AC Controlled", "Silent", "Performance", "Turbo" }, update);

    private static void SuperResolutionControls(Editor panel, ISuperResolutionState state, Action<bool> toggle,
        Action<int> scale, Action<int> sharpness, Action<bool> vsync, Action<bool> recapture, Action<SuperResolutionOptions> update)
    {
        panel.Group = null;
        panel.Toggle("Sr", "UXTU Super Resolution", state.IsUXTUSREnabled, toggle);
        panel.Choice("Scale", "Resolution Scale", state.ResScaleIndex, new[] { "Application Controlled", "Ultra Quality (77%)",
            "Quality (67%)", "Balanced (59%)", "Performance (50%)", "Ultra Performance (33%)", "Custom resolution" }, scale, "Sr");
        panel.Choice("Model", "Upscaling", state.SuperResolution.ModelIndex, new[] { "Quality", "Performance", "Capture only" },
            v => update(state.SuperResolution with { ModelIndex = v }), "Sr");
        panel.Choice("Precision", "Precision", state.SuperResolution.PrecisionIndex, new[] { "Automatic", "FP16", "FP32" },
            v => update(state.SuperResolution with { PrecisionIndex = v }), "Sr");
        panel.Slider("Sharpness", "Capture Sharpness (%)", state.Sharp, 0, 100, sharpness, "Sr");
        panel.Choice("Frames", "Frame generation", state.SuperResolution.GeneratedFrameCount,
            new[] { "Off", "2×", "3×", "4×", "5×", "6×", "7×", "8×" },
            v => update(state.SuperResolution with { GeneratedFrameCount = v }), "Sr");
        panel.Toggle("Fixed", "Fixed multiplier", state.SuperResolution.FixedFrameGeneration,
            v => update(state.SuperResolution with { FixedFrameGeneration = v }), "Sr");
        panel.Toggle("Lite", "Lightweight frame generation", state.SuperResolution.LiteFrameGeneration,
            v => update(state.SuperResolution with { LiteFrameGeneration = v }), "Sr");
        panel.Toggle("Sync", "Enable VSync", state.IsVSyncEnabled, vsync, "Sr");
        panel.Toggle("Recapture", "Auto Recapture", state.IsAutoCapEnabled, recapture, "Sr");
        panel.Toggle("Stretch", "Stretch to fill", state.SuperResolution.StretchToFill,
            v => update(state.SuperResolution with { StretchToFill = v }), "Sr");
        panel.Toggle("Screenshots", "Include in screenshots", state.SuperResolution.IncludeInScreenshots,
            v => update(state.SuperResolution with { IncludeInScreenshots = v }), "Sr");
    }
}
