using System;
using System.Linq;
using System.Threading;
using System.Windows.Threading;
using System.Threading.Tasks;
using System.Windows;
using Universal_x86_Tuning_Utility.Properties;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.AMD_Backend;
using Universal_x86_Tuning_Utility.Services;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;

namespace Universal_x86_Tuning_Utility.ViewModels
{
    public partial class AdaptiveViewModel : PageViewModel, IAdaptiveControlState
    {
        [ObservableProperty]
        private ObservableCollection<string> _powerPresetOptions = new();

        [ObservableProperty]
        private int _powerPresetIndex = -1;

        [ObservableProperty]
        private string _selectedPresetName = "";

        [ObservableProperty]
        private double _polling = 2;

        [ObservableProperty]
        private bool _isAutoSwitchEnabled = false;

        [ObservableProperty]
        private bool _canSave = false;

        [ObservableProperty]
        private bool _canStart = false;

        [ObservableProperty]
        private Wpf.Ui.Controls.SymbolRegular _startIconSymbol = Wpf.Ui.Controls.SymbolRegular.Play20;

        [ObservableProperty]
        private string _startTextText = "Start Adaptive Mode";

        [ObservableProperty]
        private bool _isPresetAutoSwitchEnabled = false;

        public bool SupportsPowerLimits => Family.SupportsPowerLimits;
        public int MaximumTemperature => Family.IsSmu8 ? Smu8Commands.MaximumTemperature : 105;
        public int PowerLimitMinimum => Family.IsSmu8 ? 5 : 8;
        public int PowerLimitMaximum => Family.IsSmu8 ? Smu8Commands.MaximumPower : 300;

        private double _temp = 10;
        public double Temp
        {
            get => _temp;
            set
            {
                if (double.IsFinite(value)) SetProperty(ref _temp, Math.Clamp(Math.Round(value), 10, MaximumTemperature));
            }
        }

        private double _powerLimit = 8;
        public double PowerLimit
        {
            get => _powerLimit;
            set
            {
                if (!double.IsFinite(value)) return;
                if (SetProperty(ref _powerLimit, Math.Clamp(Math.Round(value), PowerLimitMinimum, PowerLimitMaximum)) && MinPowerLimit > PowerLimit)
                    MinPowerLimit = PowerLimit;
            }
        }

        [ObservableProperty]
        private bool _isFpsBased;

        [ObservableProperty]
        private bool _isGpuFpsBased;

        private double _targetFps = 60;
        public double TargetFps
        {
            get => _targetFps;
            set
            {
                if (double.IsFinite(value)) SetProperty(ref _targetFps, Math.Clamp(Math.Round(value), 10, 360));
            }
        }

        private double _minPowerLimit = 8;
        public double MinPowerLimit
        {
            get => _minPowerLimit;
            set
            {
                if (double.IsFinite(value)) SetProperty(ref _minPowerLimit, Math.Clamp(Math.Round(value), 5, PowerLimit));
            }
        }

        public Visibility COVisibility => Family.UsesSmu && RyzenSmu.SMUCommands.Supports("set-coall")
            ? Visibility.Visible : Visibility.Collapsed;

        [ObservableProperty]
        private bool _isCurveEnabled = false;

        private double _curve;
        public double Curve
        {
            get => _curve;
            set
            {
                if (double.IsFinite(value)) SetProperty(ref _curve, Math.Clamp(Math.Round(value), 0, 50));
            }
        }

        [ObservableProperty]
        private Visibility _tBOiGPUVisibility = Visibility.Collapsed;

        [ObservableProperty]
        private bool _isTBOiGPUEnabled = false;

        private double _maxGfxClk = 200;
        public double MaxGfxClk
        {
            get => _maxGfxClk;
            set
            {
                if (!double.IsFinite(value)) return;
                double maximum = Math.Clamp(Math.Round(value), 200, 3400);
                if (MinGfxClk > maximum) MinGfxClk = maximum;
                SetProperty(ref _maxGfxClk, maximum);
            }
        }

        private double _minGfxClk = 200;
        public double MinGfxClk
        {
            get => _minGfxClk;
            set
            {
                if (double.IsFinite(value)) SetProperty(ref _minGfxClk, Math.Clamp(Math.Round(value), 200, MaxGfxClk));
            }
        }

        [ObservableProperty]
        private double _minCpuClk = 1000;

        [ObservableProperty]
        private SuperResolutionOptions _superResolution = new();

        [ObservableProperty]
        private bool _isUXTUSREnabled = false;

        [ObservableProperty]
        private bool _isVSyncEnabled = false;

        [ObservableProperty]
        private bool _isAutoCapEnabled = false;

        [ObservableProperty]
        private double _sharp = 35;

        [ObservableProperty]
        private int _resScaleIndex = 0;

        [ObservableProperty]
        private Visibility _aDLXVisibility = Visibility.Visible;

        [ObservableProperty]
        private bool _isRadeonGraphEnabled = false;

        [ObservableProperty]
        private bool _isAntiLagEnabled = false;

        [ObservableProperty]
        private bool _isRSREnabled = false;

        [ObservableProperty]
        private double _rSR = 100;

        [ObservableProperty]
        private bool _isBoostEnabled = false;

        [ObservableProperty]
        private double _boost = 50;

        [ObservableProperty]
        private bool _isImageSharpEnabled = false;

        [ObservableProperty]
        private double _imageSharp = 10;

        [ObservableProperty]
        private bool _isSyncEnabled = false;

        [ObservableProperty]
        private Visibility _nVIDIAVisibility = Visibility.Visible;

        [ObservableProperty]
        private bool _isNVEnabled = false;

        [ObservableProperty]
        private double _nVMaxCore = 400;

        [ObservableProperty]
        private double _nVCore = 0;

        [ObservableProperty]
        private double _nVMem = 0;

        [ObservableProperty]
        private Visibility _asusPowerVisibility = Visibility.Visible;

        [ObservableProperty]
        private int _asusPowerIndex = 0;

        [ObservableProperty] private int _windowsBoostModeIndex = 0;
        [ObservableProperty] private bool _isWindowsMinStateEnabled = false;
        [ObservableProperty] private double _windowsMinState = 5;
        [ObservableProperty] private bool _isWindowsMaxStateEnabled = false;
        [ObservableProperty] private double _windowsMaxState = 100;
        [ObservableProperty] private bool _isWindowsMaxFrequencyEnabled = false;
        [ObservableProperty] private double _windowsMaxFrequency = 5000;
        [ObservableProperty] private bool _isWindowsEppEnabled = false;
        [ObservableProperty] private double _windowsEpp = 50;
        [ObservableProperty] private bool _isWindowsCoreParkingEnabled = false;
        [ObservableProperty] private double _windowsCoreParking = 100;
        [ObservableProperty] private bool _isWindowsMaxUnparkedCoresEnabled = false;
        [ObservableProperty] private double _windowsMaxUnparkedCores = 100;
        private readonly IGraphicsHardwareService _graphics;
        private readonly IAdaptiveSensorService _sensorService;
        private readonly IAdaptiveControlService _control;
        private readonly IGameLibraryService _library;
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private CancellationTokenSource? _libraryScan;
        private AdaptivePreset? _hardwareDefaults;
        private bool _syncingGames;
        private bool _retryScan;
        private AdaptiveReadings _readings = new(0, 0, 0, 0, 0, 0, 0);
        private readonly IPresetApplicationService _application;

        private readonly IUserInteractionService _interaction;
        private int _modeVersion, _readingVersion = -1, _selectionVersion;
        private Task _modeTask = Task.CompletedTask;
        private Task _updateTask = Task.CompletedTask;
        private async void adaptive_Tick(object? sender, EventArgs e)
        {
            if (!_updateTask.IsCompleted || !_modeTask.IsCompleted || IsDisposed) return;
            _updateTask = RunAdaptiveTickAsync();
            try { await _updateTask; }
            catch (Exception error) { Serilog.Log.Error(error, "Adaptive polling failed"); }
        }
        private Task _sensorTask = Task.CompletedTask;
        private async void sensors_Tick(object? sender, EventArgs e)
        {
            if (!start || !_sensorTask.IsCompleted || !_modeTask.IsCompleted || IsDisposed) return;
            _sensorTask = ReadSensorsAsync();
            try { await _sensorTask; }
            catch (Exception error) { Serilog.Log.Error(error, "Adaptive polling failed"); }
        }
        private Task _switchTask = Task.CompletedTask;
        private async void SwitchPresetTick(object? sender, EventArgs e)
        {
            if (!_switchTask.IsCompleted || !start || !IsAutoSwitchEnabled || IsDisposed) return;
            _switchTask = SwitchPresetAsync();
            try { await _switchTask; }
            catch (Exception error) { Serilog.Log.Error(error, "Adaptive preset switching failed"); }
        }
        private bool _updating;
        public AdaptiveViewModel(IPresetApplicationService application, IUserInteractionService interaction, IGraphicsHardwareService graphics, IAdaptiveSensorService sensorService, IAdaptiveControlService control, IGameLibraryService library)
        {
            _application = application;
            _graphics = graphics;
            _sensorService = sensorService;
            _control = control;
            _library = library;
            _interaction = interaction;
            OwnTimer(adaptiveMode);
            OwnTimer(sensors);
            OwnTimer(_presetSwitch);
        }

        protected override async Task InitializeAsync()
        {
            adaptiveMode.Tick += new EventHandler(adaptive_Tick);
            sensors.Tick += new EventHandler(sensors_Tick);
            _presetSwitch.Tick += SwitchPresetTick;

            Polling = Math.Max(0.1, Settings.Default.polling);

            IsAutoSwitchEnabled = Settings.Default.autoSwitch;

            if (!Settings.Default.isASUS) AsusPowerVisibility = Visibility.Collapsed;

            await setUp();
        }

        System.Windows.Threading.DispatcherTimer adaptiveMode = new System.Windows.Threading.DispatcherTimer();
        System.Windows.Threading.DispatcherTimer sensors = new System.Windows.Threading.DispatcherTimer();
        private readonly DispatcherTimer _presetSwitch = new();
        private bool UseGpuTuning => IsTBOiGPUEnabled && TBOiGPUVisibility == Visibility.Visible;
        private bool UseGpuFpsTarget => UseGpuTuning && IsGpuFpsBased;
        private bool UseFpsTarget => SupportsPowerLimits && (IsFpsBased || UseGpuFpsTarget) && TargetFps > 0;
        bool IAdaptiveControlState.IsGpuFpsBased => UseGpuFpsTarget;

        private static AdaptivePresetManager Presets() => new(Settings.Default.Path + "adaptivePresets.json");

        partial void OnPollingChanged(double value) => UpdateIntervals();

        partial void OnIsAutoSwitchEnabledChanged(bool value)
        {
            _selectionVersion++;
            UpdateIntervals();
        }

        partial void OnIsFpsBasedChanged(bool value) => RefreshTracking();

        partial void OnIsGpuFpsBasedChanged(bool value)
        {
            if (UseGpuTuning) RefreshTracking();
        }

        partial void OnIsTBOiGPUEnabledChanged(bool value)
        {
            if (IsGpuFpsBased && TBOiGPUVisibility == Visibility.Visible) RefreshTracking();
        }

        private void RefreshTracking()
        {
            _modeVersion++;
            UpdateIntervals();
            if (start && !IsDisposed && _modeTask.IsCompleted) _modeTask = RefreshModeAsync();
        }

        private async Task RefreshModeAsync()
        {
            await Task.Yield();
            await Task.WhenAll(_sensorTask, _updateTask)
                .ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            while (start && !IsDisposed)
            {
                int version = _modeVersion;
                try
                {
                    _control.Reset();
                    await ReadSensorsAsync();
                    if (start && !IsDisposed && version == _modeVersion) await RunAdaptiveTickAsync();
                }
                catch (Exception error) { Serilog.Log.Error(error, "Adaptive mode change failed"); }
                if (version == _modeVersion) return;
            }
        }

        private void UpdateIntervals()
        {
            if (IsDisposed) return;
            double polling = double.IsFinite(Polling) ? Math.Max(0.1, Polling) : 2;
            bool tracking = start && UseFpsTarget;
            adaptiveMode.Interval = TimeSpan.FromSeconds(tracking ? Math.Clamp(polling, 0.25, 0.5) : polling);
            sensors.Interval = TimeSpan.FromSeconds(tracking ? Math.Clamp(polling, 0.25, 1) : polling);
            _presetSwitch.Interval = TimeSpan.FromSeconds(polling);
            _presetSwitch.IsEnabled = start && IsAutoSwitchEnabled;
            sensors.IsEnabled = start;
            adaptiveMode.IsEnabled = start || (IsActive && Settings.Default.polling != Polling);
        }

        protected override void OnActivated()
        {
            SyncGameOptions();
            if (_retryScan) ReloadGamesCommand.Execute(null);
            UpdateIntervals();
        }

        protected override void OnDeactivated()
        {
            if (start) return;
            adaptiveMode.Stop();
            sensors.Stop();
            _presetSwitch.Stop();
            if (!Settings.Default.isStartAdpative) _libraryScan?.Cancel();
        }

        private void OnLibraryChanged()
        {
            if (IsDisposed || _libraryScan != null || (!IsActive && !start)) return;
            _dispatcher.BeginInvoke(() =>
            {
                if (!IsDisposed && (IsActive || start)) SyncGameOptions();
            });
        }

        internal void SyncGameOptions()
        {
            var names = Game_Manager.AdaptiveGames.Select(game => game.gameName)
                .Where(name => !string.IsNullOrWhiteSpace(name)).OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .Prepend("Default").Distinct(StringComparer.Ordinal).ToArray();
            if (PowerPresetOptions.SequenceEqual(names)) return;

            var previous = SelectedPresetName;
            var selected = names.Contains(previous) ? previous : "Default";
            _syncingGames = true;
            try
            {
                PowerPresetOptions = new ObservableCollection<string>(names);
                SelectedPresetName = selected;
                OnPropertyChanged(nameof(SelectedPresetName));
                if (_hardwareDefaults != null) Presets().EnsurePresets(names, _hardwareDefaults);
            }
            catch (Exception error) { Serilog.Log.Error(error, "Could not initialise Adaptive game presets"); }
            finally { _syncingGames = false; }
            if (selected != previous) loadPreset(selected);
        }

        private async Task setUp()
        {
            try
            {
                if (_graphics.CountRadeonGpus() <= 0) ADLXVisibility = Visibility.Collapsed;
                else if (Family.IsZen && Family.TYPE == Family.ProcessorType.Amd_Apu && RyzenSmu.SMUCommands.Supports("gfx-clk"))
                    TBOiGPUVisibility = Visibility.Visible;

                if (_graphics.CountNvidiaGpus() < 1) NVIDIAVisibility = Visibility.Collapsed;

                if (Family.IsSmu8 || !SupportsPowerLimits) PowerLimit = 8;
                else if (Family.TYPE == Family.ProcessorType.Amd_Desktop_Cpu || Family.FAM == Family.RyzenFamily.DragonRange) PowerLimit = 86;
                else PowerLimit = 28;
                if (Family.IsSmu8) MinPowerLimit = 5;
                MaxGfxClk = 1900;
                MinGfxClk = 400;
                Temp = 95;
                MinCpuClk = 1500;
                NVMaxCore = 4000;
                IsPresetAutoSwitchEnabled = true;

                _hardwareDefaults = CreatePreset();
                Game_Manager.LibraryChanged += OnLibraryChanged;
                await ReloadGamesAsync();
                if (IsDisposed) return;

                CanSave = true;

                if (Settings.Default.isStartAdpative) await ToggleAdaptiveCommand.ExecuteAsync(null);
                CanStart = !IsDisposed;
            }
            catch (Exception ex) { Serilog.Log.Error(ex, "Operation failed in AdaptiveViewModel"); }
        }

        internal bool IsRunning => start;
        private bool start;
        private Task? _shutdown;

        private async Task FinishPollingAsync()
        {
            await Task.WhenAll(_sensorTask, _updateTask, _switchTask, _modeTask)
                .ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
            try { _control.Reset(); }
            finally { _sensorService.Close(); }
        }

        [RelayCommand]
        private async Task ToggleAdaptiveAsync()
        {
            await ToggleAdaptiveMode();
        }

        private bool _widgetToggle;

        internal async Task<bool> SetRunningFromWidgetAsync(bool running)
        {
            if (IsDisposed || ToggleAdaptiveCommand.IsRunning || _widgetToggle) return false;
            if (start == running) return Settings.Default.isAdaptiveModeRunning == running;
            _widgetToggle = true;
            try
            {
                await ToggleAdaptiveCommand.ExecuteAsync(null);
                return start == running && Settings.Default.isAdaptiveModeRunning == running;
            }
            finally { _widgetToggle = false; }
        }

        private async Task ToggleAdaptiveMode()
        {
            if (IsDisposed) return;
            try
            {
                if (start)
                {
                    start = false;
                    StartIconSymbol = Wpf.Ui.Controls.SymbolRegular.Play20;
                    StartTextText = "Start Adaptive Mode";
                    UpdateIntervals();
                    await (_shutdown ??= FinishPollingAsync());
                    LastAppliedSettingsService.ClearPremade();
                    Settings.Default.isAdaptiveModeRunning = false;
                    Settings.Default.Save();

                }
                else
                {
                    _shutdown = null;
                    StartIconSymbol = Wpf.Ui.Controls.SymbolRegular.Stop20;
                    StartTextText = "Stop Adaptive Mode";
                    _sensorTask = OpenSensorsAsync();
                    await _sensorTask;
                    if (IsDisposed) return;
                    _control.Reset();
                    Settings.Default.isAdaptiveModeRunning = true;
                    await GamePresetService.UpdateAsync(null);
                    if (IsDisposed) return;
                    start = true;
                    UpdateIntervals();
                    if (_readingVersion != _modeVersion) _modeTask = RefreshModeAsync();
                    Settings.Default.Save();
                    LastAppliedSettingsService.ClearPremade();
                }
            }
            catch (Exception error)
            {
                if (IsDisposed) return;
                start = false;
                UpdateIntervals();
                await (_shutdown ??= FinishPollingAsync());
                Settings.Default.isAdaptiveModeRunning = false;
                Settings.Default.Save();
                StartIconSymbol = Wpf.Ui.Controls.SymbolRegular.Play20;
                StartTextText = "Start Adaptive Mode";
                if (_widgetToggle) Serilog.Log.Warning(error, "Could not change Adaptive Mode from Game Bar");
                else _interaction.ShowError(error.Message);
            }
        }


        private async Task RunAdaptiveTickAsync()
        {
            if (_updating || IsDisposed) return;
            _updating = true;
            try
            {
                if (start && _readingVersion == _modeVersion) await update();
                if (IsDisposed) return;
                if (Settings.Default.polling != Polling)
                {
                    Settings.Default.polling = Polling;
                    Settings.Default.Save();
                }
            }
            finally
            {
                _updating = false;
                if (!start) adaptiveMode.Stop();
            }
        }


        private void loadPreset(string presetName)
        {
            try
            {
                var presets = Presets();
                var myPreset = presets.GetPreset(presetName) ?? presets.GetPreset("Default") ?? _hardwareDefaults;

                if (myPreset != null)
                {
                    IsPresetAutoSwitchEnabled = myPreset.isAutoSwitch;

                    Temp = myPreset.Temp;
                    PowerLimit = myPreset.Power;
                    MinPowerLimit = myPreset.MinPowerLimit;
                    TargetFps = myPreset.TargetFps > 0 ? myPreset.TargetFps : 60;
                    IsFpsBased = SupportsPowerLimits && myPreset.IsFpsBased && myPreset.TargetFps > 0;
                    Curve = myPreset.CO;
                    MaxGfxClk = myPreset.MaxGFX;
                    MinGfxClk = myPreset.minGFX;
                    MinCpuClk = myPreset.minCPU;

                    IsCurveEnabled = COVisibility == Visibility.Visible && myPreset.isCO;
                    IsTBOiGPUEnabled = TBOiGPUVisibility == Visibility.Visible && myPreset.isGFX;
                    IsGpuFpsBased = TBOiGPUVisibility == Visibility.Visible && myPreset.IsGpuFpsBased;

                    IsRadeonGraphEnabled = ADLXVisibility == Visibility.Visible && myPreset.isRadeonGraphics;
                    IsAntiLagEnabled = myPreset.isAntiLag;
                    IsRSREnabled = myPreset.isRSR;
                    IsBoostEnabled = myPreset.isBoost;
                    IsImageSharpEnabled = myPreset.isImageSharp;
                    IsSyncEnabled = myPreset.isSync;
                    RSR = myPreset.rsr;
                    Boost = myPreset.boost;
                    ImageSharp = myPreset.imageSharp;

                    IsNVEnabled = NVIDIAVisibility == Visibility.Visible && myPreset.isNVIDIA;
                    NVMaxCore = myPreset.nvMaxCoreClk;
                    NVCore = myPreset.nvCoreClk;
                    NVMem = myPreset.nvMemClk;

                    AsusPowerIndex = myPreset.asusPowerProfile;
                    WindowsBoostModeIndex = myPreset.windowsBoostMode;
                    IsWindowsMinStateEnabled = myPreset.isWindowsMinState;
                    WindowsMinState = myPreset.windowsMinState;
                    IsWindowsMaxStateEnabled = myPreset.isWindowsMaxState;
                    WindowsMaxState = myPreset.windowsMaxState;
                    IsWindowsMaxFrequencyEnabled = myPreset.isWindowsMaxFrequency;
                    WindowsMaxFrequency = myPreset.windowsMaxFrequency;
                    IsWindowsEppEnabled = myPreset.isWindowsEpp;
                    WindowsEpp = myPreset.windowsEpp;
                    IsWindowsCoreParkingEnabled = myPreset.isWindowsCoreParking;
                    WindowsCoreParking = myPreset.windowsCoreParking;
                    IsWindowsMaxUnparkedCoresEnabled = myPreset.isWindowsMaxUnparkedCores;
                    WindowsMaxUnparkedCores = myPreset.windowsMaxUnparkedCores;

                    SuperResolution = (myPreset.SuperResolution ?? new()) with { };
                    IsUXTUSREnabled = myPreset.SuperResolutionEnabled;
                    IsVSyncEnabled = myPreset.isVsync;
                    IsAutoCapEnabled = myPreset.isRecap;
                    Sharp = myPreset.Sharpness;
                    ResScaleIndex = myPreset.ResScaleIndex;
                }
            }
            catch (Exception ex) { Serilog.Log.Error(ex, "Operation failed in AdaptiveViewModel"); }
        }

        private AdaptivePreset CreatePreset() => new()
        {
            Temp = (int)Temp,
            Power = (int)PowerLimit,
            IsFpsBased = SupportsPowerLimits && IsFpsBased,
            IsGpuFpsBased = TBOiGPUVisibility == Visibility.Visible && IsGpuFpsBased,
            TargetFps = (int)TargetFps,
            MinPowerLimit = (int)MinPowerLimit,
            CO = (int)Curve,
            minGFX = (int)MinGfxClk,
            MaxGFX = (int)MaxGfxClk,
            minCPU = (int)MinCpuClk,
            isCO = COVisibility == Visibility.Visible && IsCurveEnabled,
            isGFX = UseGpuTuning,
            rsr = (int)RSR,
            boost = (int)Boost,
            imageSharp = (int)ImageSharp,
            isRadeonGraphics = (bool)IsRadeonGraphEnabled,
            isRSR = (bool)IsRSREnabled,
            isBoost = (bool)IsBoostEnabled,
            isAntiLag = (bool)IsAntiLagEnabled,
            isImageSharp = (bool)IsImageSharpEnabled,
            isSync = (bool)IsSyncEnabled,
            isNVIDIA = (bool)IsNVEnabled,
            nvMaxCoreClk = (int)NVMaxCore,
            nvCoreClk = (int)NVCore,
            nvMemClk = (int)NVMem,
            asusPowerProfile = (int)AsusPowerIndex,
            windowsBoostMode = WindowsBoostModeIndex,
            isWindowsMinState = IsWindowsMinStateEnabled,
            windowsMinState = (int)WindowsMinState,
            isWindowsMaxState = IsWindowsMaxStateEnabled,
            windowsMaxState = (int)WindowsMaxState,
            isWindowsMaxFrequency = IsWindowsMaxFrequencyEnabled,
            windowsMaxFrequency = (int)WindowsMaxFrequency,
            isWindowsEpp = IsWindowsEppEnabled,
            windowsEpp = (int)WindowsEpp,
            isWindowsCoreParking = IsWindowsCoreParkingEnabled,
            windowsCoreParking = (int)WindowsCoreParking,
            isWindowsMaxUnparkedCores = IsWindowsMaxUnparkedCoresEnabled,
            windowsMaxUnparkedCores = (int)WindowsMaxUnparkedCores,
            SuperResolution = SuperResolution with { },
            SuperResolutionEnabled = IsUXTUSREnabled,
            isVsync = (bool)IsVSyncEnabled,
            isRecap = (bool)IsAutoCapEnabled,
            Sharpness = (int)Sharp,
            ResScaleIndex = (int)ResScaleIndex,
            isAutoSwitch = (bool)IsPresetAutoSwitchEnabled
        };

        internal bool SaveSelectedPreset()
        {
            if (!CanSave || IsDisposed || string.IsNullOrWhiteSpace(SelectedPresetName)) return false;
            Presets().SavePreset(SelectedPresetName, CreatePreset());
            return true;
        }

        internal bool SavePresetAutoSwitch()
        {
            if (!CanSave || IsDisposed || string.IsNullOrWhiteSpace(SelectedPresetName) || SelectedPresetName == "Default") return false;
            var presets = Presets();
            var preset = presets.GetPreset(SelectedPresetName);
            if (preset == null) return false;
            if (preset.isAutoSwitch == IsPresetAutoSwitchEnabled) return true;
            preset = preset.Copy();
            preset.isAutoSwitch = IsPresetAutoSwitchEnabled;
            presets.SavePreset(SelectedPresetName, preset);
            return true;
        }

        [RelayCommand]
        private async Task ReloadGamesAsync()
        {
            if (IsDisposed || _libraryScan != null) return;
            _retryScan = false;
            using var scan = _libraryScan = new CancellationTokenSource();
            try
            {
                await _library.RefreshAsync(scan.Token);
            }
            catch (OperationCanceledException) when (scan.IsCancellationRequested) { _retryScan = true; }
            catch (Exception error) { Serilog.Log.Error(error, "Could not refresh Adaptive games"); }
            finally { _libraryScan = null; }
            if (!IsDisposed && (IsActive || start || Settings.Default.isStartAdpative)) SyncGameOptions();
        }

        [RelayCommand]
        private void SavePreset()
        {
            try { SaveSelectedPreset(); }
            catch (Exception ex) { Serilog.Log.Error(ex, "Operation failed in AdaptiveViewModel"); }
        }

        private async Task OpenSensorsAsync()
        {
            await _sensorService.OpenAsync();
            if (!IsDisposed) await ReadSensorsAsync();
        }

        private async Task ReadSensorsAsync()
        {
            int version = _modeVersion;
            var readings = await _sensorService.ReadAsync(UseFpsTarget, UseGpuTuning, UseGpuFpsTarget);
            if (IsDisposed || version != _modeVersion) return;
            _readings = readings;
            _readingVersion = version;
        }

        private async Task SwitchPresetAsync()
        {
            int selection = _selectionVersion;
            var game = await _sensorService.FindRunningGameAsync();
            if (selection == _selectionVersion && start && IsAutoSwitchEnabled && !IsDisposed &&
                PowerPresetOptions.Contains(game) && SelectedPresetName != game)
                SelectedPresetName = game;
        }


        private Task update() => _control.UpdateAsync(this, _readings, Settings.Default.isASUS);


        [RelayCommand]
        private void SaveAutoSwitch()
        {
            Settings.Default.autoSwitch = (bool)IsAutoSwitchEnabled;
            Settings.Default.Save();
        }


        partial void OnSelectedPresetNameChanged(string value)
        {
            _selectionVersion++;
            if (!_syncingGames && !string.IsNullOrWhiteSpace(value)) loadPreset(value);
        }

        partial void OnIsBoostEnabledChanged(bool value)
        {
            if (value) { IsRSREnabled = false; IsAntiLagEnabled = false; }
        }

        partial void OnIsAntiLagEnabledChanged(bool value)
        {
            if (value) IsBoostEnabled = false;
        }

        partial void OnIsRSREnabledChanged(bool value)
        {
            if (value) { IsBoostEnabled = false; IsImageSharpEnabled = false; }
        }

        partial void OnIsImageSharpEnabledChanged(bool value)
        {
            if (value) IsRSREnabled = false;
        }
        public override Task StopAsync()
        {
            var baseStop = base.StopAsync();
            return Task.WhenAll(baseStop, _shutdown ?? Task.CompletedTask,
                ToggleAdaptiveCommand.ExecutionTask ?? Task.CompletedTask,
                ReloadGamesCommand.ExecutionTask ?? Task.CompletedTask);
        }

        public override void Dispose()
        {
            if (IsDisposed) return;
            Game_Manager.LibraryChanged -= OnLibraryChanged;
            start = false;
            base.Dispose();
            _libraryScan?.Cancel();
            _shutdown ??= FinishPollingAsync();
            Settings.Default.isAdaptiveModeRunning = false;
        }
    }
}
