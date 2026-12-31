using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.Models;
using Universal_x86_Tuning_Utility.SuperResolution.Models;
using Universal_x86_Tuning_Utility.Services;
using Universal_x86_Tuning_Utility.Services.Performance;

namespace Universal_x86_Tuning_Utility.ViewModels
{
    public partial class PerformanceOverlayViewModel : ObservableObject, IDisposable
    {
        private const double BaseDesignWidth = 1090;
        private const double BaseDesignHeight = 435;
        private const double BaseGraphWidth = 190;
        private const double BaseGraphHeight = 56;
        private const double BaseMemoryBarWidth = 96;
        private const int MaximumGraphSamples = 60;

        private readonly IHardwareMonitoringService _hardware;
        private readonly IFpsMonitoringService _fps;
        private readonly DispatcherTimer _timer;
        private readonly List<Point> _graphPoints = new(MaximumGraphSamples);
        private readonly Queue<double> _frameTimes = new();
        private readonly Queue<double> _onePercentFrameTimes = new();
        private readonly Queue<double> _pointOnePercentFrameTimes = new();
        private readonly Queue<double> _gpuPower = new();
        private readonly Queue<double> _cpuPower = new();
        private IDisposable? _hardwareLease;
        private IDisposable? _fpsLease;
        private DateTime _nextHardwareUpdateUtc = DateTime.MinValue;
        private DateTime _nextGraphUpdateUtc = DateTime.MinValue;
        private DateTime _nextDisplayUpdateUtc = DateTime.MinValue;
        private HardwareMonitoringCategory _categories;
        private bool _monitoring;
        private Task<HardwareMetricsSnapshot>? _hardwareRead;
        private bool _disposed;

        [ObservableProperty] private Visibility _contentVisibility = Visibility.Visible;
        [ObservableProperty] private double _windowWidth = BaseDesignWidth;
        [ObservableProperty] private double _windowHeight = BaseDesignHeight;
        [ObservableProperty] private double _overlayOpacity = 0.95;
        [ObservableProperty] private bool _showFps = true;
        [ObservableProperty] private bool _showFrameTimes = true;
        [ObservableProperty] private bool _showGpu = true;
        [ObservableProperty] private bool _showCpu = true;
        [ObservableProperty] private bool _showMemory = true;
        [ObservableProperty] private bool _showBattery = true;
        [ObservableProperty] private bool _showGraphs = true;
        private SessionStatistics? _scalingSample;
        [ObservableProperty] private string? _scalingRate;
        [ObservableProperty] private int? _currentFps;
        [ObservableProperty] private int? _onePercentLowFps;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(ZeroPointOnePercentLowFps))]
        private int? _pointOnePercentLowFps;
        [ObservableProperty] private double? _frameTimeMs;
        [ObservableProperty] private double? _onePercentFrameTimeMs;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(ZeroPointOnePercentFrameTimeMs))]
        private double? _pointOnePercentFrameTimeMs;
        [ObservableProperty] private string _graphicsApi = "-";
        [ObservableProperty] private int? _gpuTemperature;
        [ObservableProperty] private int? _gpuUsage;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(GpuPowerLineVisibility), nameof(PowerGraphVisibility), nameof(BottomGraphsVisibility))]
        private int? _gpuPowerWatts;
        [ObservableProperty] private int? _gpuClockMhz;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(GpuMemoryText), nameof(GpuMemoryUsageBarWidth))]
        private double _gpuMemoryUsedGb;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(GpuMemoryText), nameof(GpuMemoryUsageBarWidth), nameof(GpuSparklineVisibility))]
        private double _gpuMemoryTotalGb;
        [ObservableProperty] private int? _cpuTemperature;
        [ObservableProperty] private int? _cpuUsage;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(CpuPowerLineVisibility), nameof(PowerGraphVisibility), nameof(BottomGraphsVisibility))]
        private int? _cpuPowerWatts;
        [ObservableProperty] private int? _cpuClockMhz;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(SystemMemoryText), nameof(SystemMemoryUsageBarWidth))]
        private double _systemMemoryUsedGb;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(SystemMemoryText), nameof(SystemMemoryUsageBarWidth), nameof(CpuSparklineVisibility))]
        private double _systemMemoryTotalGb;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryText), nameof(BatteryPercentText), nameof(BatteryStatusText), nameof(BatteryPowerText), nameof(BatteryTileVisibility))]
        private bool _hasBattery;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryText), nameof(BatteryPercentText), nameof(BatteryRingGeometry))]
        private int _batteryPercent;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryText), nameof(BatteryStatusText), nameof(BatteryStateIconGeometry))]
        private bool _isBatteryCharging;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryStatusText))]
        private bool _isPluggedIn;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryPowerText))]
        private double _batteryPowerWatts;
        [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryTimeText), nameof(BatteryTimeRemainingText))]
        private int _batteryTimeRemainingMinutes;
        [ObservableProperty] private PointCollection _frameTimePoints = new();
        [ObservableProperty] private PointCollection _onePercentFrameTimePoints = new();
        [ObservableProperty, NotifyPropertyChangedFor(nameof(ZeroPointOnePercentFrameTimePoints))]
        private PointCollection _pointOnePercentFrameTimePoints = new();
        [ObservableProperty] private PointCollection _gpuPowerPoints = new();
        [ObservableProperty] private PointCollection _cpuPowerPoints = new();
        [ObservableProperty] private string _frameTimeAxisMaxText = "10";
        [ObservableProperty] private string _frameTimeAxisMidText = "5";
        [ObservableProperty] private string _frameTimeAxisMinText = "0";
        [ObservableProperty] private string _powerAxisMaxText = "50";
        [ObservableProperty] private string _powerAxisMidText = "25";
        [ObservableProperty] private string _powerAxisMinText = "0";

        public double DesignWidth => BaseDesignWidth;
        public double DesignHeight => BaseDesignHeight;
        public int TargetProcessId { get; private set; }
        public FontFamily OverlayFontFamily { get; } = new("Cascadia Mono");
        public Brush PrimaryTextBrush { get; } = CreateBrush("#F5F7F7");
        public Brush MutedTextBrush { get; } = CreateBrush("#D2D8D9");
        public Brush PanelBackgroundBrush { get; } = CreateBrush("#D20A1114");
        public Brush PanelBorderBrush { get; } = CreateBrush("#704A5C61");
        public Brush SeparatorBrush { get; } = CreateBrush("#806A797D");
        public Brush GraphGridLineBrush { get; } = CreateBrush("#4A607176");
        public Brush GpuBrush { get; } = CreateBrush("#00F5FF");
        public Brush CpuBrush { get; } = CreateBrush("#F13CFF");
        public Brush FrameTimeBrush { get; } = CreateBrush("#F5F7F7");
        public Brush OnePercentBrush { get; } = CreateBrush("#00E5FF");
        public Brush ZeroPointOnePercentBrush { get; } = CreateBrush("#FF2CFF");
        public Brush BatteryBrush { get; } = CreateBrush("#39FF14");
        public Brush BatteryRingBackgroundBrush { get; } = CreateBrush("#7054666A");
        public Brush MemoryBarBackgroundBrush { get; } = CreateBrush("#5054666A");
        public Thickness PanelBorderThickness => new(1);
        public CornerRadius PanelCornerRadius => new(6);
        public CornerRadius MemoryBarCornerRadius => new(4);
        public double LabelFontSize => 16;
        public double ValueFontSize => 17;
        public double LegendFontSize => 14;
        public double FpsFontSize => 60;
        public double FpsUnitFontSize => 23;
        public double HardwareLabelFontSize => 21;
        public double GraphTitleFontSize => 16;
        public double AxisFontSize => 13;
        public double GraphColumnWidth => BaseGraphWidth;
        public double GraphWidth => BaseGraphWidth;
        public double GraphHeight => BaseGraphHeight;
        public double GraphMidY => BaseGraphHeight / 2;
        public double GraphGridLineThickness => 1;
        public double GraphStrokeThickness => 1.5;
        public double MemoryBarWidth => BaseMemoryBarWidth;
        public double MemoryBarHeight => 8;
        public int? ZeroPointOnePercentLowFps => PointOnePercentLowFps;
        public double? ZeroPointOnePercentFrameTimeMs => PointOnePercentFrameTimeMs;
        public PointCollection ZeroPointOnePercentFrameTimePoints => PointOnePercentFrameTimePoints;
        public string GpuMemoryText => $"{GpuMemoryUsedGb:0.0} / {GpuMemoryTotalGb:0.0} GB";
        public string SystemMemoryText => $"{SystemMemoryUsedGb:0.0} / {SystemMemoryTotalGb:0.0} GB";
        public string BatteryText => HasBattery ? IsBatteryCharging ? LocalizationService.Format("{0}% charging", BatteryPercent) : $"{BatteryPercent}%" : LocalizationService.Get("No battery");
        public string BatteryTimeText => BatteryTimeRemainingMinutes > 0
            ? LocalizationService.Format("{0} h {1} min", BatteryTimeRemainingMinutes / 60, BatteryTimeRemainingMinutes % 60)
            : "-";
        public string BatteryPercentText => HasBattery ? $"{Math.Clamp(BatteryPercent, 0, 100)}%" : "-";
        public string BatteryStatusText => !HasBattery ? LocalizationService.Get("No battery")
            : IsBatteryCharging ? LocalizationService.Get("Charging")
            : IsPluggedIn ? LocalizationService.Get("Plugged in") : LocalizationService.Get("Discharging");
        public string BatteryTimeRemainingText => BatteryTimeText;
        public string BatteryPowerText => HasBattery ? $"{BatteryPowerWatts:0.0} W" : "-";
        public double GpuMemoryUsageBarWidth => CalculateUsageWidth(GpuMemoryUsedGb, GpuMemoryTotalGb);
        public double SystemMemoryUsageBarWidth => CalculateUsageWidth(SystemMemoryUsedGb, SystemMemoryTotalGb);
        public Geometry BatteryRingGeometry => CreateBatteryRingGeometry(BatteryPercent);
        public Geometry BatteryStateIconGeometry => IsBatteryCharging ? ChargingGeometry : BatteryGeometry;
        public Visibility LeftPanelVisibility => ToVisibility(ShowFps || ShowFrameTimes);
        public Visibility FpsBlockVisibility => ToVisibility(ShowFps);
        public Visibility LowFpsBlockVisibility => ToVisibility(ShowFps);
        public Visibility FrameTimeStatsVisibility => ToVisibility(ShowFrameTimes);
        public Visibility ApiBlockVisibility => ToVisibility(ShowFps);
        public Visibility BatteryTileVisibility => ToVisibility(ShowBattery && HasBattery);
        public Visibility GpuRowVisibility => ToVisibility(ShowGpu);
        public Visibility CpuRowVisibility => ToVisibility(ShowCpu || ShowMemory);
        public Visibility GpuSparklineVisibility => ToVisibility(ShowGpu && GpuMemoryTotalGb > 0);
        public Visibility CpuSparklineVisibility => ToVisibility((ShowCpu || ShowMemory) && SystemMemoryTotalGb > 0);
        private bool HasPower => ShowGpu && GpuPowerWatts.HasValue || ShowCpu && CpuPowerWatts.HasValue;
        public Visibility BottomGraphsVisibility => ToVisibility(ShowGraphs && (ShowFrameTimes || HasPower));
        public Visibility FrameTimeGraphVisibility => ToVisibility(ShowGraphs && ShowFrameTimes);
        public Visibility PowerGraphVisibility => ToVisibility(ShowGraphs && HasPower);
        public Visibility FrameTimeLineVisibility => ToVisibility(ShowGraphs && ShowFrameTimes);
        public Visibility OnePercentFrameTimeLineVisibility => ToVisibility(ShowGraphs && ShowFrameTimes);
        public Visibility ZeroPointOnePercentFrameTimeLineVisibility => ToVisibility(ShowGraphs && ShowFrameTimes);
        public Visibility GpuPowerLineVisibility => ToVisibility(ShowGraphs && ShowGpu && GpuPowerWatts.HasValue);
        public Visibility CpuPowerLineVisibility => ToVisibility(ShowGraphs && ShowCpu && CpuPowerWatts.HasValue);

        private static Geometry ChargingGeometry { get; } = CreateFrozenGeometry("M9,0 L2,10 H7 L5,18 L14,7 H9 Z");
        private static Geometry BatteryGeometry { get; } = CreateFrozenGeometry("M0,3 H14 V15 H0 Z M14,7 H17 V11 H14 Z");

        public PerformanceOverlayViewModel(IHardwareMonitoringService hardware, IFpsMonitoringService fps)
        {
            _hardware = hardware ?? throw new ArgumentNullException(nameof(hardware));
            _fps = fps ?? throw new ArgumentNullException(nameof(fps));
            _timer = new DispatcherTimer(DispatcherPriority.Background);
            _timer.Tick += UpdateMetrics;
            LocalizationService.CultureChanged += OnCultureChanged;
        }

        internal void UpdateSuperResolution(SessionStatistics? sample)
        {
            _scalingSample = sample;
            UpdateCurrentFps(_fps.Latest);
            ScalingRate = sample is { } stats
                ? LocalizationService.Format("{0} ({1} {2:0.##}×) FPS",
                    stats.SubmittedRate, stats.CapturedRate, stats.EffectiveMultiplier)
                : null;
        }

        private void UpdateCurrentFps(FpsMetricsSnapshot fps) =>
            CurrentFps = _scalingSample?.SubmittedRate ?? (fps.IsAvailable ? fps.Fps : null);

        private void OnCultureChanged(object? sender, EventArgs e)
        {
            OnPropertyChanged(nameof(BatteryText));
            OnPropertyChanged(nameof(BatteryStatusText));
            OnPropertyChanged(nameof(BatteryTimeText));
            OnPropertyChanged(nameof(BatteryTimeRemainingText));
            if (_scalingSample.HasValue) UpdateSuperResolution(_scalingSample);
        }

        public void ApplyOptions(OverlayOptions options)
        {
            ThrowIfDisposed();

            double scale = IsFinite(options.Scale) && options.Scale > 0 ? Math.Clamp(options.Scale, 0.3, 3.0) : 1.0;
            double opacity = IsFinite(options.Opacity) ? Math.Clamp(options.Opacity, 0.0, 1.0) : 0.95;
            int refreshInterval = Math.Max(16, options.RefreshIntervalMs);

            WindowWidth = BaseDesignWidth * scale;
            WindowHeight = BaseDesignHeight * scale;
            OverlayOpacity = opacity;
            ShowFps = options.ShowFps;
            ShowFrameTimes = options.ShowFrameTimes;
            ShowGpu = options.ShowGpu;
            ShowCpu = options.ShowCpu;
            ShowMemory = options.ShowMemory;
            ShowBattery = options.ShowBattery;
            ShowGraphs = options.ShowGraphs;
            _timer.Interval = TimeSpan.FromMilliseconds(refreshInterval);
            NotifyVisibilityProperties();

            if (_monitoring)
                UpdateSources();
        }

        public void StartMonitoring()
        {
            ThrowIfDisposed();

            if (_monitoring)
                return;

            UpdateSources();
            _monitoring = true;
        }

        private void UpdateSources()
        {
            HardwareMonitoringCategory categories = HardwareMonitoringCategory.None;
            if (ShowCpu)
                categories |= HardwareMonitoringCategory.Cpu;
            if (ShowMemory)
                categories |= HardwareMonitoringCategory.Memory;
            if (ShowGpu)
                categories |= HardwareMonitoringCategory.Gpu;
            if (ShowBattery)
                categories |= HardwareMonitoringCategory.Battery;

            if (categories != _categories)
            {
                _hardwareLease?.Dispose();
                _hardwareLease = null;
                _categories = HardwareMonitoringCategory.None;
                if (categories != HardwareMonitoringCategory.None)
                    _hardwareLease = _hardware.Acquire(categories);
                _categories = categories;
                _nextHardwareUpdateUtc = DateTime.MinValue;
            }

            if (ShowFps || ShowFrameTimes)
                _fpsLease ??= _fps.Acquire();
            else
            {
                _fpsLease?.Dispose();
                _fpsLease = null;
            }

            if (_hardwareLease == null && _fpsLease == null)
            {
                _timer.Stop();
                return;
            }
            if (_timer.IsEnabled)
                return;

            _nextGraphUpdateUtc = DateTime.MinValue;
            UpdateMetrics(this, EventArgs.Empty);
            _timer.Start();
        }

        public void StopMonitoring()
        {
            _monitoring = false;
            _categories = HardwareMonitoringCategory.None;
            _timer.Stop();
            _hardwareLease?.Dispose();
            _hardwareLease = null;
            _fpsLease?.Dispose();
            _fpsLease = null;
        }

        public void SetContentVisible(bool visible)
        {
            if (_disposed)
                return;

            ContentVisibility = visible ? Visibility.Visible : Visibility.Hidden;

            if (visible)
                StartMonitoring();
            else
                StopMonitoring();
        }

        private void UpdateMetrics(object? sender, EventArgs e)
        {
            if (_disposed)
                return;

            try
            {
                DateTime now = DateTime.UtcNow;
                if (_hardwareRead?.IsCompleted == true)
                {
                    var completed = _hardwareRead;
                    _hardwareRead = null;
                    if (completed.IsCompletedSuccessfully)
                        ApplyHardware(completed.Result);
                    else if (completed.IsFaulted)
                        Serilog.Log.Debug(completed.Exception, "Overlay hardware reading failed");
                }
                if (_hardwareLease != null && _hardwareRead == null && now >= _nextHardwareUpdateUtc)
                {
                    _nextHardwareUpdateUtc = now.AddSeconds(1);
                    _hardwareRead = Task.Run(_hardware.ReadSnapshot);
                }

                FpsMetricsSnapshot fps = _fps.Latest;

                if (now >= _nextDisplayUpdateUtc)
                {
                    TargetProcessId = fps.ProcessId;
                    OnPropertyChanged(nameof(TargetProcessId));
                    _nextDisplayUpdateUtc = now.AddSeconds(1);
                }

                UpdateCurrentFps(fps);
                OnePercentLowFps = fps.IsAvailable ? fps.OnePercentLowFps : null;
                PointOnePercentLowFps = fps.IsAvailable ? fps.PointOnePercentLowFps : null;
                FrameTimeMs = fps.IsAvailable ? fps.FrameTimeMs : null;
                OnePercentFrameTimeMs = fps.IsAvailable ? fps.OnePercentFrameTimeMs : null;
                PointOnePercentFrameTimeMs = fps.IsAvailable ? fps.PointOnePercentFrameTimeMs : null;
                GraphicsApi = fps.GraphicsApi == "N/A" ? "-" : fps.GraphicsApi;

                if (ShowGraphs && now >= _nextGraphUpdateUtc)
                {
                    if (ShowFrameTimes && fps.IsAvailable)
                    {
                        Add(_frameTimes, fps.FrameTimeMs);
                        Add(_onePercentFrameTimes, fps.OnePercentFrameTimeMs);
                        Add(_pointOnePercentFrameTimes, fps.PointOnePercentFrameTimeMs);
                        UpdateFrameTimeGraph();
                    }

                    if (ShowGpu || ShowCpu)
                    {
                        if (ShowGpu && GpuPowerWatts is int gpuWatts) Add(_gpuPower, gpuWatts);
                        else _gpuPower.Clear();
                        if (ShowCpu && CpuPowerWatts is int cpuWatts) Add(_cpuPower, cpuWatts);
                        else _cpuPower.Clear();
                        if (HasPower) UpdatePowerGraph();
                    }

                    _nextGraphUpdateUtc = now.AddSeconds(1);
                }
            }
            catch
            {
            }
        }

        private void UpdateFrameTimeGraph()
        {
            double axisMaximum = CalculateAxisMaximum(10, _frameTimes, _onePercentFrameTimes, _pointOnePercentFrameTimes);

            FrameTimePoints = BuildPoints(_frameTimes, BaseGraphWidth, BaseGraphHeight, axisMaximum);
            OnePercentFrameTimePoints = BuildPoints(_onePercentFrameTimes, BaseGraphWidth, BaseGraphHeight, axisMaximum);
            PointOnePercentFrameTimePoints = BuildPoints(_pointOnePercentFrameTimes, BaseGraphWidth, BaseGraphHeight, axisMaximum);
            FrameTimeAxisMaxText = FormatAxisValue(axisMaximum, true);
            FrameTimeAxisMidText = FormatAxisValue(axisMaximum / 2.0, true);
            FrameTimeAxisMinText = "0";
        }

        private void UpdatePowerGraph()
        {
            double axisMaximum = CalculateAxisMaximum(50, _gpuPower, _cpuPower);

            GpuPowerPoints = BuildPoints(_gpuPower, BaseGraphWidth, BaseGraphHeight, axisMaximum);
            CpuPowerPoints = BuildPoints(_cpuPower, BaseGraphWidth, BaseGraphHeight, axisMaximum);
            PowerAxisMaxText = FormatAxisValue(axisMaximum, false);
            PowerAxisMidText = FormatAxisValue(axisMaximum / 2.0, false);
            PowerAxisMinText = "0";
        }

        private void ApplyHardware(HardwareMetricsSnapshot hardware)
        {
            GpuTemperature = hardware.GpuTemperature > 0 ? hardware.GpuTemperature : null;
            GpuUsage = hardware.HasGpuUsage ? hardware.GpuUsage : null;
            GpuPowerWatts = hardware.GpuPowerWatts;
            GpuClockMhz = hardware.GpuClockMhz > 0 ? hardware.GpuClockMhz : null;
            GpuMemoryUsedGb = hardware.GpuMemoryUsedGb;
            GpuMemoryTotalGb = hardware.GpuMemoryTotalGb;
            CpuTemperature = hardware.CpuTemperature > 0 ? hardware.CpuTemperature : null;
            CpuUsage = hardware.HasCpuUsage ? hardware.CpuUsage : null;
            CpuPowerWatts = hardware.HasCpuPower ? hardware.CpuPowerWatts : null;
            CpuClockMhz = hardware.CpuClockMhz > 0 ? hardware.CpuClockMhz : null;
            SystemMemoryUsedGb = hardware.SystemMemoryUsedGb;
            SystemMemoryTotalGb = hardware.SystemMemoryTotalGb;
            HasBattery = hardware.HasBattery;
            BatteryPercent = hardware.BatteryPercent;
            IsBatteryCharging = hardware.IsBatteryCharging;
            IsPluggedIn = hardware.OnAc;
            BatteryPowerWatts = hardware.BatteryPowerWatts;
            BatteryTimeRemainingMinutes = hardware.BatteryTimeRemainingMinutes;
        }

        private void NotifyVisibilityProperties()
        {
            OnPropertyChanged(nameof(LeftPanelVisibility));
            OnPropertyChanged(nameof(FpsBlockVisibility));
            OnPropertyChanged(nameof(LowFpsBlockVisibility));
            OnPropertyChanged(nameof(FrameTimeStatsVisibility));
            OnPropertyChanged(nameof(ApiBlockVisibility));
            OnPropertyChanged(nameof(BatteryTileVisibility));
            OnPropertyChanged(nameof(GpuRowVisibility));
            OnPropertyChanged(nameof(CpuRowVisibility));
            OnPropertyChanged(nameof(GpuSparklineVisibility));
            OnPropertyChanged(nameof(CpuSparklineVisibility));
            OnPropertyChanged(nameof(BottomGraphsVisibility));
            OnPropertyChanged(nameof(FrameTimeGraphVisibility));
            OnPropertyChanged(nameof(PowerGraphVisibility));
            OnPropertyChanged(nameof(FrameTimeLineVisibility));
            OnPropertyChanged(nameof(OnePercentFrameTimeLineVisibility));
            OnPropertyChanged(nameof(ZeroPointOnePercentFrameTimeLineVisibility));
            OnPropertyChanged(nameof(GpuPowerLineVisibility));
            OnPropertyChanged(nameof(CpuPowerLineVisibility));
        }

        private static void Add(Queue<double> values, double value)
        {
            double safeValue = IsFinite(value) ? Math.Max(0, value) : 0;
            values.Enqueue(safeValue);

            while (values.Count > MaximumGraphSamples)
                values.Dequeue();
        }

        private PointCollection BuildPoints(Queue<double> samples, double width, double height, double axisMaximum)
        {
            _graphPoints.Clear();

            if (samples.Count == 0)
                return new PointCollection();

            double maximum = Math.Max(1, axisMaximum);
            double drawableHeight = Math.Max(1, height - 1);

            int index = 0;
            foreach (double sample in samples)
            {
                double x = samples.Count == 1 ? 0 : index * width / (samples.Count - 1);
                double y = drawableHeight - Math.Clamp(sample / maximum, 0, 1) * drawableHeight;
                _graphPoints.Add(new Point(x, y));
                index++;
            }

            var points = new PointCollection(_graphPoints);
            points.Freeze();
            return points;
        }

        private static double CalculateAxisMaximum(double minimum, Queue<double> first, Queue<double> second, Queue<double>? third = null)
        {
            double maximum = Math.Max(0, minimum);
            Include(first);
            Include(second);
            if (third != null) Include(third);

            void Include(Queue<double> samples)
            {
                foreach (double sample in samples)
                    maximum = Math.Max(maximum, sample);
            }

            if (!IsFinite(maximum) || maximum <= 0)
                return Math.Max(1, minimum);

            double paddedMaximum = maximum * 1.1;
            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(paddedMaximum)));
            double step = magnitude / 2.0;

            if (!IsFinite(step) || step <= 0)
                step = 1;

            return Math.Max(Math.Max(1, minimum), Math.Ceiling(paddedMaximum / step) * step);
        }

        private static string FormatAxisValue(double value, bool allowDecimal)
        {
            if (!IsFinite(value))
                return "0";

            return allowDecimal && value < 10 ? value.ToString("0.#") : value.ToString("0");
        }

        private static double CalculateUsageWidth(double used, double total)
        {
            if (!IsFinite(used) || !IsFinite(total) || total <= 0)
                return 0;

            return Math.Clamp(used / total, 0, 1) * BaseMemoryBarWidth;
        }

        private static Geometry CreateBatteryRingGeometry(int percentage)
        {
            double progress = Math.Clamp(percentage, 0, 100) / 100.0;
            if (progress <= 0)
                return Geometry.Empty;

            const double centre = 36;
            const double radius = 33;
            double endAngle = -90 + 359.999 * progress;
            double radians = endAngle * Math.PI / 180.0;
            Point start = new(centre, centre - radius);
            Point end = new(centre + radius * Math.Cos(radians), centre + radius * Math.Sin(radians));
            var figure = new PathFigure
            {
                StartPoint = start,
                IsClosed = false,
                IsFilled = false
            };
            figure.Segments.Add(new ArcSegment
            {
                Point = end,
                Size = new Size(radius, radius),
                SweepDirection = SweepDirection.Clockwise,
                IsLargeArc = progress > 0.5
            });
            var geometry = new PathGeometry(new[] { figure });
            geometry.Freeze();
            return geometry;
        }

        private static Geometry CreateFrozenGeometry(string data)
        {
            Geometry geometry = Geometry.Parse(data);
            geometry.Freeze();
            return geometry;
        }

        private static Brush CreateBrush(string colour)
        {
            var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(colour)!;
            brush.Freeze();
            return brush;
        }

        private static Visibility ToVisibility(bool visible)
        {
            return visible ? Visibility.Visible : Visibility.Collapsed;
        }

        private static bool IsFinite(double value)
        {
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(PerformanceOverlayViewModel));
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            LocalizationService.CultureChanged -= OnCultureChanged;
            _timer.Tick -= UpdateMetrics;
            StopMonitoring();
            GC.SuppressFinalize(this);
        }
    }
}
