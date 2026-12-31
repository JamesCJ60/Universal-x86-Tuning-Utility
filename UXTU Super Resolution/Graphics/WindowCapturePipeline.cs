using System.Diagnostics;
using Universal_x86_Tuning_Utility.SuperResolution.Models;
using Universal_x86_Tuning_Utility.SuperResolution.Services;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using System.Runtime.InteropServices;

namespace Universal_x86_Tuning_Utility.SuperResolution.Graphics;

internal sealed class WindowCapturePipeline : IDisposable
{
    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow(nint window, in Guid itemId);
    }

    private static GraphicsCaptureItem CreateCaptureItem(nint window)
    {
        var factory = GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
        var pointer = factory.CreateForWindow(window, new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"));
        try
        {
            return GraphicsCaptureItem.FromAbi(pointer);
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    private const int FramePoolBufferCount = 4;
    private const int CaptureIntervalHistoryLength = 9;
    private readonly GpuUpscaleRenderer _renderer;
    private readonly nint _sourceWindow;
    private readonly GraphicsCaptureItem _captureItem;
    private readonly Direct3D11CaptureFramePool _framePool;
    private readonly GraphicsCaptureSession _captureSession;
    private readonly Stopwatch _statisticsClock = Stopwatch.StartNew();
    private readonly object _framePoolSync = new();
    private readonly AutoResetEvent _frameReady = new(false);
    private readonly AutoResetEvent? _stopRequested;
    private readonly Thread _renderThread;
    private readonly Func<bool> _newerFrameAvailable;
    private Direct3D11CaptureFrame? _pendingFrame;
    private SizeInt32 _captureSize;
    private int _disposed;
    private int _faulted;
    private long _captureCount;
    private int _outputCount;
    private int _generatedCount;
    private int _droppedGeneratedCount;
    private double _latencyTotal;
    private int _latencySamples;
    private readonly double[] _deliveryDelays = new double[CaptureIntervalHistoryLength];
    private int _deliveryIndex;
    private int _deliveryCount;
    private double _deliveryFloor;
    private double _minimumDeliveryDelay;
    private double _lastObservedCaptureTimeMilliseconds;
    private double _observedCaptureIntervalMilliseconds = 16.7;
    private double _observedShortCaptureIntervalMilliseconds = 16.7;
    private readonly double[] _captureIntervalHistory =
        new double[CaptureIntervalHistoryLength];
    private readonly double[] _sortedIntervals =
        new double[CaptureIntervalHistoryLength];
    private int _captureIntervalHistoryCount;
    private int _captureIntervalHistoryIndex;
    private TimeSpan? _lastProcessedTimestamp;
    private int _sourceWidth;
    private int _sourceHeight;
    private int _attemptedGeneratedCount;
    private int _rejectedPresentCount;
    private double _captureCopyTotal;
    private double _pacingWaitTotal;
    private double _gpuWaitTotal;
    private double _pipelineTotal;
    private int _overheadSamples;
    private int _fullCycleSamples;
    private double _fullCycleTotal;
    private int _gpuSamples;
    private int _blendSamples;
    private double _peakBlendMilliseconds;
    private double _upscaleTotal, _motionTotal, _presentTotal, _blendTotal;
    private readonly DiagnosticsLog? _diagnosticsLog;

    public string? DiagnosticsLogPath => _diagnosticsLog?.FilePath;
    public int PanelRefreshHz { get; set; } = 60;

    public WindowCapturePipeline(
        nint sourceWindow,
        GpuUpscaleRenderer renderer,
        bool writeDiagnosticsLog = false)
    {
        _renderer = renderer;
        _newerFrameAvailable = () => Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _pendingFrame) is not null;
        _sourceWindow = sourceWindow;

        _captureItem = CreateCaptureItem(sourceWindow);

        SizeInt32 size = _captureItem.Size;
        if (size.Width <= 0 || size.Height <= 0)
            throw new InvalidOperationException("The selected window does not currently have a capturable surface.");
        _captureSize = size;

        _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            renderer.WinRtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            FramePoolBufferCount,
            size);
        try
        {
            _captureSession = _framePool.CreateCaptureSession(_captureItem);
        }
        catch
        {
            _framePool.Dispose();
            throw;
        }

        try
        {
            _captureSession.IsCursorCaptureEnabled = false;
        }
        catch
        {
        }

        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348))
                _captureSession.IsBorderRequired = false;
        }
        catch
        {
        }

        try
        {
            if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
                _captureSession.MinUpdateInterval = TimeSpan.FromMilliseconds(1);
        }
        catch
        {
        }

        _framePool.FrameArrived += OnFrameArrived;
        _captureItem.Closed += OnCaptureItemClosed;
        _renderThread = new Thread(RenderLoop)
        {
            IsBackground = true,
            Name = "UXTU Super Resolution capture renderer",

            Priority = ThreadPriority.Highest
        };
        if (writeDiagnosticsLog)
            _diagnosticsLog = DiagnosticsLog.TryCreate();
        if (_renderer.FixedFrameGeneration)
            _stopRequested = new AutoResetEvent(false);
        _renderer.SetCaptureWakeEvent(_stopRequested ?? _frameReady, _renderer.FixedFrameGeneration
            ? () => Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _faulted) != 0
            : _newerFrameAvailable);
        _renderThread.Start();
    }

    public event EventHandler<SessionStatistics>? StatisticsUpdated;
    public event EventHandler<string>? Faulted;

    public void Start()
    {
        _statisticsClock.Restart();
        _captureSession.StartCapture();
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            Volatile.Read(ref _faulted) != 0)
        {
            return;
        }

        Direct3D11CaptureFrame? latest = null;
        try
        {
            lock (_framePoolSync)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                TimeSpan? latestTimestamp = null;
                Direct3D11CaptureFrame? next;
                while ((next = sender.TryGetNextFrame()) is not null)
                {
                    Interlocked.Increment(ref _captureCount);
                    latestTimestamp = next.SystemRelativeTime;
                    UpdateObservedCaptureInterval(latestTimestamp);
                    latest?.Dispose();
                    latest = next;
                }

                if (latest is null)
                    return;

                if (_renderer.RequestedExtraFrames > 0)
                    ObserveDeliveryDelay(latestTimestamp);

                Direct3D11CaptureFrame? replaced =
                    Interlocked.Exchange(
                        ref _pendingFrame,
                        latest);
                latest = null;
                if (replaced is null)
                    _frameReady.Set();
                else
                    replaced.Dispose();
            }
        }
        catch (Exception exception)
        {
            ReportFault(
                _renderer.DescribeGpuFailure(exception));
        }
        finally
        {
            latest?.Dispose();
        }
    }

    private void RenderLoop()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _faulted) == 0)
            {
                if (!_frameReady.WaitOne(1000))
                {
                    PublishStatisticsIfDue();
                    continue;
                }

                while (Volatile.Read(ref _pendingFrame) is not null &&
                       Volatile.Read(ref _disposed) == 0 && Volatile.Read(ref _faulted) == 0)
                {
                    if (!_renderer.TryPrepareCapture())
                    {
                        PublishStatisticsIfDue();
                        continue;
                    }

                    if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _faulted) != 0)
                        return;

                    SizeInt32 size;
                    using (var frame = Interlocked.Exchange(ref _pendingFrame, null))
                    {
                        if (frame is null)
                            break;

                        size = frame.ContentSize;
                        if (size.Width <= 0 || size.Height <= 0 ||
                            (size.Width == _captureSize.Width && size.Height == _captureSize.Height))
                        {
                            ProcessFrame(frame, size);
                            continue;
                        }
                    }

                    RecreateFramePool(size);
                }
            }
        }
        catch (Exception exception)
        {
            if (Volatile.Read(ref _disposed) == 0)
                ReportFault(_renderer.DescribeGpuFailure(exception));
        }
    }

    private void ClearPendingFrames() =>
        Interlocked.Exchange(ref _pendingFrame, null)?.Dispose();

    private void ProcessFrame(
        Direct3D11CaptureFrame frame,
        SizeInt32 contentSize)
    {
        int captureWidth = contentSize.Width > 0
            ? contentSize.Width
            : _captureSize.Width;
        int captureHeight = contentSize.Height > 0
            ? contentSize.Height
            : _captureSize.Height;
        CaptureRegion captureRegion = CaptureRegionResolver.Resolve(
            _sourceWindow,
            captureWidth,
            captureHeight);
        _sourceWidth = captureRegion.Width;
        _sourceHeight = captureRegion.Height;
        TimeSpan? capturedAt = frame.SystemRelativeTime;
        double capturedFrameAge = GetCapturedFrameAgeMilliseconds(capturedAt);
        double arrivalGapMilliseconds = (capturedAt - _lastProcessedTimestamp)?.TotalMilliseconds ?? 0;
        _lastProcessedTimestamp = capturedAt;
        RenderFrameResult renderResult = _renderer.Render(
            frame.Surface,
            captureRegion,
            capturedAt,
            Volatile.Read(
                ref _observedCaptureIntervalMilliseconds),
            _newerFrameAvailable,
            captureArrivalGapMilliseconds: arrivalGapMilliseconds,
            shortCaptureIntervalMilliseconds: Volatile.Read(
                ref _observedShortCaptureIntervalMilliseconds),
            deliveryFloorMilliseconds: _renderer.RequestedExtraFrames > 0
                ? Math.Clamp(Volatile.Read(ref _deliveryFloor), 0, Math.Max(0, capturedFrameAge))
                : 0);
        _outputCount += renderResult.PresentedFrames;
        _generatedCount += renderResult.GeneratedFrames;
        _droppedGeneratedCount +=
            renderResult.DroppedGeneratedFrames;
        if (_diagnosticsLog is not null)
        {
            _attemptedGeneratedCount +=
                _renderer.AttemptedGeneratedFrames;
            _rejectedPresentCount += _renderer.RejectedPresents;
            _captureCopyTotal += _renderer.CaptureCopyMilliseconds;
            _pacingWaitTotal += _renderer.PacingWaitMilliseconds;
            _gpuWaitTotal += _renderer.GpuWaitMilliseconds;
            _pipelineTotal += _renderer.PipelineWorkMilliseconds;
            _overheadSamples++;
            if (_renderer.GpuFullCycleMilliseconds > 0)
            {
                _fullCycleSamples++;
                _fullCycleTotal += _renderer.GpuFullCycleMilliseconds;
            }
        }
        if (_renderer.GpuUpscaleMilliseconds > 0)
        {
            _gpuSamples++;
            _upscaleTotal += _renderer.GpuUpscaleMilliseconds;
            _motionTotal += _renderer.GpuMotionMilliseconds;
            _presentTotal += _renderer.GpuPresentMilliseconds;
        }
        if (_renderer.GpuGeneratedFrameMilliseconds > 0)
        {
            _blendSamples += _renderer.GpuGeneratedSamples;
            _peakBlendMilliseconds = Math.Max(_peakBlendMilliseconds, _renderer.GpuGeneratedPeakMilliseconds);
            _blendTotal += _renderer.GpuGeneratedTotalMilliseconds;
        }

        if (capturedFrameAge >= 0)
        {
            double latency =
                capturedFrameAge +
                renderResult.NewestFrameSubmitMilliseconds;
            if (latency is >= 0 and < 1000)
            {
                _latencyTotal += latency;
                _latencySamples++;
            }
        }

        PublishStatisticsIfDue();
    }

    private void ObserveDeliveryDelay(TimeSpan? timestamp)
    {
        double delay = GetCapturedFrameAgeMilliseconds(timestamp);
        if (delay < 0 || delay > 250)
            return;
        bool replacingMinimum = _deliveryCount == _deliveryDelays.Length &&
            _deliveryDelays[_deliveryIndex] == _minimumDeliveryDelay;
        _deliveryDelays[_deliveryIndex] = delay;
        _deliveryIndex = (_deliveryIndex + 1) % _deliveryDelays.Length;
        _deliveryCount = Math.Min(_deliveryCount + 1, _deliveryDelays.Length);
        if (_deliveryCount == 1 || delay <= _minimumDeliveryDelay)
            _minimumDeliveryDelay = delay;
        else if (replacingMinimum)
        {
            _minimumDeliveryDelay = delay;
            foreach (double sample in _deliveryDelays)
                _minimumDeliveryDelay = Math.Min(_minimumDeliveryDelay, sample);
        }
        Volatile.Write(ref _deliveryFloor, _deliveryCount < 3 ? 0 : Math.Max(0, _minimumDeliveryDelay - 0.5));
    }

    private void ResetCadence()
    {
        _captureIntervalHistoryCount = 0;
        _captureIntervalHistoryIndex = 0;
        _deliveryIndex = _deliveryCount = 0;
        Volatile.Write(ref _deliveryFloor, 0);
    }

    private void UpdateObservedCaptureInterval(TimeSpan? capturedAt)
    {
        if (capturedAt is not TimeSpan timestamp)
            return;

        double currentMilliseconds = timestamp.TotalMilliseconds;
        if (currentMilliseconds <= _lastObservedCaptureTimeMilliseconds)
        {
            if (currentMilliseconds < _lastObservedCaptureTimeMilliseconds)
            {
                ResetCadence();
                _lastObservedCaptureTimeMilliseconds = currentMilliseconds;
            }
            return;
        }

        if (_lastObservedCaptureTimeMilliseconds > 0)
        {
            double gap = currentMilliseconds - _lastObservedCaptureTimeMilliseconds;
            if (gap > 250 || (_captureIntervalHistoryCount > 0 &&
                gap > _observedCaptureIntervalMilliseconds * 2.5 + 8.0))
            {
                ResetCadence();
                _lastObservedCaptureTimeMilliseconds = currentMilliseconds;
                return;
            }

            double interval = Math.Max(1.0, gap);

            int position = _captureIntervalHistoryCount;
            if (position == CaptureIntervalHistoryLength)
            {
                double expired = _captureIntervalHistory[_captureIntervalHistoryIndex];
                if (expired == interval)
                {
                    _captureIntervalHistoryIndex = (_captureIntervalHistoryIndex + 1) % CaptureIntervalHistoryLength;
                    _lastObservedCaptureTimeMilliseconds = currentMilliseconds;
                    return;
                }

                position = 0;
                while (_sortedIntervals[position] != expired)
                    position++;
                while (position + 1 < CaptureIntervalHistoryLength && _sortedIntervals[position + 1] < interval)
                {
                    _sortedIntervals[position] = _sortedIntervals[position + 1];
                    position++;
                }
            }
            else
            {
                _captureIntervalHistoryCount++;
            }
            _captureIntervalHistory[_captureIntervalHistoryIndex] = interval;
            _captureIntervalHistoryIndex = (_captureIntervalHistoryIndex + 1) % CaptureIntervalHistoryLength;
            while (position > 0 && _sortedIntervals[position - 1] > interval)
            {
                _sortedIntervals[position] = _sortedIntervals[position - 1];
                position--;
            }
            _sortedIntervals[position] = interval;
            double median = _sortedIntervals[
                _captureIntervalHistoryCount / 2];
            double lowerBound = median * 0.5;
            double upperBound = median * 2.0;
            double intervalSum = 0;
            int intervalSamples = 0;
            for (int index = 0;
                 index < _captureIntervalHistoryCount;
                 index++)
            {
                double sample = _sortedIntervals[index];
                if (sample >= lowerBound && sample <= upperBound)
                {
                    intervalSum += sample;
                    intervalSamples++;
                }
            }

            Volatile.Write(
                ref _observedCaptureIntervalMilliseconds,
                intervalSamples > 0
                    ? intervalSum / intervalSamples
                    : median);

            Volatile.Write(
                ref _observedShortCaptureIntervalMilliseconds,
                _sortedIntervals[
                    Math.Min(
                        _captureIntervalHistoryCount - 1,
                        _captureIntervalHistoryCount / 5)]);
        }

        _lastObservedCaptureTimeMilliseconds = currentMilliseconds;
    }

    private void RecreateFramePool(SizeInt32 contentSize)
    {
        lock (_framePoolSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            ClearPendingFrames();
            _lastObservedCaptureTimeMilliseconds = 0;
            ResetCadence();
            _lastProcessedTimestamp = null;
            _captureSize = contentSize;
            _framePool.Recreate(
                _renderer.WinRtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                FramePoolBufferCount,
                contentSize);
        }
    }

    private static double GetCapturedFrameAgeMilliseconds(
        TimeSpan? capturedAt)
    {
        if (capturedAt is not TimeSpan timestamp)
            return -1;

        TimeSpan now = TimeSpan.FromSeconds(
            Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
        return Math.Max(0, (now - timestamp).TotalMilliseconds);
    }

    private void PublishStatisticsIfDue()
    {
        double seconds = _statisticsClock.Elapsed.TotalSeconds;
        if (seconds < 1)
            return;

        double gpuUpscale = _upscaleTotal / Math.Max(1, _gpuSamples);
        double gpuMotion = _motionTotal / Math.Max(1, _gpuSamples);
        double gpuPresent = _presentTotal / Math.Max(1, _gpuSamples);
        double gpuGeneratedFrame = _blendTotal / Math.Max(1, _blendSamples);
        double latency = _latencySamples > 0
            ? _latencyTotal / _latencySamples
            : _renderer.LastRenderMilliseconds;
        long capturedFrames =
            Interlocked.Exchange(
                ref _captureCount,
                0);
        _statisticsClock.Restart();
        double captureRate = capturedFrames / seconds;
        _renderer.UpdateCapturePriority(captureRate, (_outputCount - _generatedCount) / seconds);
        StatisticsUpdated?.Invoke(this, new SessionStatistics(
            captureRate,
            _outputCount / seconds,
            _generatedCount / seconds,
            _droppedGeneratedCount / seconds,
            latency,
            _sourceWidth,
            _sourceHeight,
            _renderer.OutputWidth,
            _renderer.OutputHeight,
            gpuUpscale,
            gpuGeneratedFrame,
            gpuMotion,
            gpuPresent)
        {
            GpuTotalMilliseconds = _gpuSamples > 0
                ? (_upscaleTotal + _blendTotal + _motionTotal + _presentTotal) / _gpuSamples
                : 0
        });

        if (_diagnosticsLog is not null)
        {
            double samples = Math.Max(1, _overheadSamples);
            double generatedPerSecond = _generatedCount / seconds;
            double gpuLoadPercent =
                ((gpuUpscale +
                  gpuMotion +
                  gpuPresent) *
                 (capturedFrames / seconds) +
                 gpuGeneratedFrame *
                 generatedPerSecond) /
                10.0;
            _diagnosticsLog.Append(new DiagnosticsSample(
                capturedFrames / seconds,
                _outputCount / seconds,
                PanelRefreshHz,
                generatedPerSecond,
                _droppedGeneratedCount / seconds,
                _attemptedGeneratedCount / seconds,
                _rejectedPresentCount / seconds,
                latency,
                gpuUpscale,
                gpuGeneratedFrame,
                gpuMotion,
                gpuPresent,
                gpuLoadPercent,
                _captureCopyTotal / samples,
                _pacingWaitTotal / samples,
                _gpuWaitTotal / samples,
                _pipelineTotal / samples,
                _sourceWidth,
                _sourceHeight,
                _renderer.OutputWidth,
                _renderer.OutputHeight,
                PresentationWindow.OutputIsLayered,
                _renderer.RequestedExtraFrames,
                _renderer.VblankPaced,
                _blendSamples,
                _peakBlendMilliseconds,
                _fullCycleSamples,
                _fullCycleTotal / Math.Max(1, _fullCycleSamples)));
        }

        _outputCount = 0;
        _generatedCount = 0;
        _droppedGeneratedCount = 0;
        _latencyTotal = 0;
        _latencySamples = 0;
        _attemptedGeneratedCount = 0;
        _rejectedPresentCount = 0;
        _captureCopyTotal = 0;
        _pacingWaitTotal = 0;
        _gpuWaitTotal = 0;
        _pipelineTotal = 0;
        _overheadSamples = 0;
        _fullCycleSamples = 0;
        _fullCycleTotal = 0;
        _gpuSamples = _blendSamples = 0;
        _peakBlendMilliseconds = 0;
        _upscaleTotal = _motionTotal = _presentTotal = _blendTotal = 0;
    }

    private void OnCaptureItemClosed(GraphicsCaptureItem sender, object args) =>
        ReportFault("The source window was closed.");

    private void ReportFault(string message)
    {
        if (Interlocked.Exchange(ref _faulted, 1) == 0)
            Faulted?.Invoke(this, message);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _framePool.FrameArrived -= OnFrameArrived;
        _captureItem.Closed -= OnCaptureItemClosed;
        _stopRequested?.Set();
        _captureSession.Dispose();
        _frameReady.Set();
        _renderThread.Join();
        _renderer.SetCaptureWakeEvent(null, null);

        lock (_framePoolSync)
        {
            ClearPendingFrames();
            _framePool.Dispose();
        }

        _stopRequested?.Dispose();
        _frameReady.Dispose();
        _diagnosticsLog?.Dispose();
    }
}
