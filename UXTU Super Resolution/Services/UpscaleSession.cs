using System.Windows.Threading;
using Universal_x86_Tuning_Utility.SuperResolution.Graphics;
using Universal_x86_Tuning_Utility.SuperResolution.Interop;
using Universal_x86_Tuning_Utility.SuperResolution.Models;

namespace Universal_x86_Tuning_Utility.SuperResolution.Services;

public sealed class UpscaleSession : IAsyncDisposable
{
    private readonly WindowTarget _target;
    private readonly UpscaleConfiguration _configuration;
    private readonly SourceWindowController _windowController;
    private PresentationWindow? _presentation;
    private GpuUpscaleRenderer? _renderer;
    private WindowCapturePipeline? _capturePipeline;
    private CursorRoutingService? _cursorRouting;
    private readonly object _lifetime = new();
    private Dispatcher? _dispatcher;
    private Task? _startup;
    private Task? _shutdown;
    private volatile bool _stopping;
    private volatile bool _started;

    public UpscaleSession(WindowTarget target, UpscaleConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(configuration.Scaling);
        ArgumentNullException.ThrowIfNull(configuration.GraphicsAdapter);
        if (configuration.IsFrameGenerationEnabled && configuration.GeneratedFrameCount is < 0 or > UpscaleConfiguration.MaxGeneratedFrames)
            throw new ArgumentOutOfRangeException(nameof(configuration), "Select zero to seven extra frames.");
        if (!double.IsFinite(configuration.Sharpness) || configuration.Sharpness is < 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(configuration), "Sharpness must be between zero and one.");
        if ((configuration.CustomSourceWidth.HasValue != configuration.CustomSourceHeight.HasValue) ||
            (configuration.Scaling.IsCustom && !configuration.CustomSourceWidth.HasValue))
            throw new ArgumentException("Supply both custom source dimensions.", nameof(configuration));
        _target = target;
        _configuration = configuration;
        _windowController = new SourceWindowController(target.Handle);
    }

    public event EventHandler<SessionStatistics>? StatisticsUpdated;
    public event EventHandler<string>? Faulted;

    public string BackendDescription => _renderer?.BackendDescription ?? "Direct3D 12";

    public bool IsRunning => _started && !_stopping;
    public string? DiagnosticsLogPath => _capturePipeline?.DiagnosticsLogPath;

    public Task StartAsync()
    {
        lock (_lifetime)
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (_startup is not null)
                return _startup;
            return _startup = StartOnCaptureThreadAsync();
        }
    }

    private async Task StartOnCaptureThreadAsync()
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (NativeMethods.SetThreadDpiAwarenessContext(NativeMethods.PerMonitorAwareV2) == 0)
                    throw new System.ComponentModel.Win32Exception();

                ready.SetResult(Dispatcher.CurrentDispatcher);
                Dispatcher.Run();
            }
            catch (Exception error)
            {
                if (!ready.TrySetException(error))
                    OnFaulted(this, error.Message);
            }
        })
        {
            Name = "UXTU Super Resolution",
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        _dispatcher = await ready.Task.ConfigureAwait(false);
        try
        {
            await _dispatcher.InvokeAsync(StartCoreAsync).Task.Unwrap().ConfigureAwait(false);
        }
        catch
        {
            _dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            throw;
        }
    }

    private void CheckStopping()
    {
        if (_stopping)
            throw new OperationCanceledException("The session was stopped during startup.");
    }

    private async Task StartCoreAsync()
    {
        CheckStopping();
        WindowCatalog catalog = new();
        nint sourceWindow = catalog.FindCurrentHandle(_target);
        if (sourceWindow == nint.Zero)
            throw new InvalidOperationException("The selected window is no longer available. Refresh the window list and try again.");

        if (!Windows.Graphics.Capture.GraphicsCaptureSession.IsSupported())
            throw new PlatformNotSupportedException("Windows Graphics Capture is not supported on this system.");

        _windowController.UseCurrentWindow(sourceWindow);
        MonitorDescriptor monitor = catalog.GetMonitor(sourceWindow);

        try
        {
            _windowController.ResizeForScale(
                monitor,
                _configuration.Scaling.ScaleFactor,
                _configuration.CustomSourceWidth,
                _configuration.CustomSourceHeight);
            if (_configuration.Scaling.ScaleFactor is not null ||
                _configuration.Scaling.IsCustom)
            {
                sourceWindow = await FindStableSourceWindowAsync(catalog).ConfigureAwait(true);
                _windowController.UseCurrentWindow(sourceWindow);
            }

            CheckStopping();
            monitor = catalog.GetMonitor(sourceWindow);
            _presentation = new PresentationWindow(monitor)
            {
                IncludeInScreenshots = _configuration.IncludeInScreenshots
            };
            _presentation.Show();

            if (_presentation.Handle == nint.Zero)
                throw new InvalidOperationException("The fullscreen presentation surface could not be created.");

            _renderer = GpuUpscaleRenderer.Create(
                _presentation.Handle,
                monitor.Width,
                monitor.Height,
                monitor.RefreshRate,
                _configuration);
            _capturePipeline = new WindowCapturePipeline(
                sourceWindow,
                _renderer,
                _configuration.WriteDiagnosticsLog)
            {
                PanelRefreshHz = monitor.RefreshRate
            };
            _capturePipeline.StatisticsUpdated += OnStatisticsUpdated;
            _capturePipeline.Faulted += OnFaulted;
            if (!await ActivateSourceAsync().ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    "Windows could not return input focus to the selected window.");
            }

            await _presentation.Dispatcher.InvokeAsync(() =>
            {
                CheckStopping();
                _presentation.EnsureTopmost();
                _cursorRouting = new CursorRoutingService(
                    sourceWindow,
                    monitor,
                    _presentation,
                    _configuration.StretchToFill);
                _cursorRouting.Start();
                _capturePipeline.Start();
                _started = true;
            });
        }
        catch
        {
            await DisposeOnOwningDispatcherAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<bool> ActivateSourceAsync()
    {
        PresentationWindow presentation = _presentation
            ?? throw new InvalidOperationException(
                "The fullscreen presentation surface is unavailable.");
        for (int attempt = 0; attempt < 5; attempt++)
        {
            CheckStopping();
            bool active =
                await presentation.Dispatcher.InvokeAsync(
                    _windowController.Activate);
            if (active)
                return true;

            await Task.Delay(30).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<nint> FindStableSourceWindowAsync(WindowCatalog catalog)
    {
        nint previousHandle = nint.Zero;
        int stableSamples = 0;

        for (int attempt = 0; attempt < 20; attempt++)
        {
            await Task.Delay(attempt == 0 ? 250 : 100).ConfigureAwait(true);

            CheckStopping();
            nint currentHandle = catalog.FindCurrentHandle(_target);
            if (currentHandle == nint.Zero)
            {
                previousHandle = nint.Zero;
                stableSamples = 0;
                continue;
            }

            if (currentHandle == previousHandle)
                stableSamples++;
            else
            {
                previousHandle = currentHandle;
                stableSamples = 1;
            }

            if (stableSamples >= 3)
                return currentHandle;
        }

        throw new InvalidOperationException(
            "The selected application did not expose a stable window after it was resized.");
    }

    private void OnStatisticsUpdated(
        object? sender,
        SessionStatistics statistics)
    {
        StatisticsUpdated?.Invoke(this, statistics);
    }

    private void OnFaulted(object? sender, string message) =>
        Faulted?.Invoke(this, message);

    public Task StopAsync()
    {
        lock (_lifetime)
        {
            _stopping = true;
            return _shutdown ??= _startup is null
                ? Task.CompletedTask
                : StopCoreAsync();
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task StopCoreAsync()
    {
        try
        {
            await _startup!.ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        Dispatcher dispatcher = _dispatcher!;
        try
        {
            await dispatcher.InvokeAsync(() => DisposeCoreAsync().AsTask()).Task.Unwrap().ConfigureAwait(false);
        }
        finally
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
        }
    }

    private async ValueTask DisposeOnOwningDispatcherAsync()
    {
        if (_presentation is not null &&
            !_presentation.Dispatcher.CheckAccess())
        {
            Task cleanup = await _presentation.Dispatcher.InvokeAsync(
                () => DisposeCoreAsync().AsTask());
            await cleanup.ConfigureAwait(false);
            return;
        }

        await DisposeCoreAsync().ConfigureAwait(true);
    }

    private async ValueTask DisposeCoreAsync()
    {
        _started = false;
        try
        {
            await ReleasePipelineAsync();
        }
        finally
        {
            try
            {
                _presentation?.Close();
                _presentation = null;
            }
            finally
            {
                _windowController.Restore();
            }
        }
    }

    private async Task ReleasePipelineAsync()
    {
        _cursorRouting?.Dispose();
        _cursorRouting = null;

        WindowCapturePipeline? capturePipeline = _capturePipeline;
        GpuUpscaleRenderer? renderer = _renderer;
        _capturePipeline = null;
        _renderer = null;

        if (capturePipeline is not null)
        {
            capturePipeline.StatisticsUpdated -= OnStatisticsUpdated;
            capturePipeline.Faulted -= OnFaulted;
        }

        if (capturePipeline is not null || renderer is not null)
        {
            await Task.Run(() =>
            {
                try
                {
                    capturePipeline?.Dispose();
                }
                finally
                {
                    renderer?.Dispose();
                }
            }).ConfigureAwait(true);
        }
    }
}
