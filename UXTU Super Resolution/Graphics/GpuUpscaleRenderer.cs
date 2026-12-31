using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Universal_x86_Tuning_Utility.SuperResolution.Interop;
using Universal_x86_Tuning_Utility.SuperResolution.Models;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D12;
using Vortice.DXGI;
using Vortice.Mathematics;
using Windows.Graphics.DirectX.Direct3D11;
using static Vortice.Direct3D11.D3D11;
using static Vortice.Direct3D12.D3D12;
using static Vortice.DXGI.DXGI;
using WinRtDirect3DDevice = Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice;

namespace Universal_x86_Tuning_Utility.SuperResolution.Graphics;

internal sealed class GpuUpscaleRenderer : IDisposable
{

    private const int BufferCount = 3;
    private const int QualityIntermediateSrvIndex = 2;
    private const int QualityResolvedSrvIndex = 4;
    private const int MotionVectorSrvIndex = 6;
    private const int MotionVectorFilteredSrvIndex = 7;
    private const int UpscaledCurrentSrvIndex = 8;
    private const int UpscaledPreviousSrvIndex = 9;
    private const int LumaPyramidCurrentSrvIndex = 12;
    private const int LumaPyramidPreviousSrvIndex = 13;

    private const int UpscaledSwappedPairSrvIndex = 14;
    private const int UpscaledSwappedPreviousSrvIndex = 15;

    private const int QualitySwappedResolvePairSrvIndex = 18;
    private const int QualitySwappedPostPairSrvIndex = 20;
    private const int QualitySingleHistoryPairSrvIndex = 22;
    private const int QualitySingleSwappedPairSrvIndex = 24;
    private const int MotionCoarseSrvIndex = 26;
    private const int LumaPyramidSwappedPairSrvIndex = 27;
    private const int ShaderResourceDescriptorCount = 29;
    private const int MotionCoarseDownscale = 32;
    private const int MotionVectorDownscale = 8;
    private const Format LumaPyramidFormat = Format.R16_Float;
    private const Format MotionSearchFormat = Format.R16G16_Float;
    private Format MotionVectorFormat => _configuration.LiteFrameGeneration
        ? MotionSearchFormat : Format.R16G16B16A16_Float;
    private const uint WaitObject0 = 0;
    private const uint MaximumGeneratedFrameWaitMilliseconds = 20;
    private const int GpuFenceWaitTimeoutMilliseconds = 500;
    internal const double FixedHistoryTimeoutMilliseconds = 500;
    private const double CaptureRateChangeThreshold = 0.15;

    private const double PacingSpinThresholdMilliseconds = 0.04;

    private const int CleanIntervalsBeforeRaisingFrameCount = 10;
    private const int StrainedIntervalsBeforeLoweringFrameCount = 3;
    private const double MinimumGeneratedSlotMilliseconds = 1.0;

    private const double ScheduleFollowWeight = 0.2;
    private const double ScheduleSpanLowerBound = 0.75;
    private const double ScheduleSpanUpperBound = 1.15;
    private const int TimestampSlotCount = GeneratedTimestampSlot + 2 * UpscaleConfiguration.MaxGeneratedFrames;
    private const int UpscaleTimestampSlot = 0;
    private const int PresentTimestampSlot = 2;
    private const int GeneratedTimestampSlot = MotionTimestampSlot + 2;
    private const int MotionTimestampSlot = PresentTimestampSlot + 2;
    private const uint CreateWaitableTimerHighResolution = 0x00000002;
    private const uint TimerModifyStateAndSynchronise = 0x00100002;
    private const string SerialisedCaptureInteropSwitch =
        "UXTU.SuperResolution.SerializedCaptureInterop";
    private const string NvidiaReadbackInteropSwitch =
        "UXTU.SuperResolution.NvidiaReadbackInterop";
    private const int DxgiErrorWasStillDrawing =
        unchecked((int)0x887A000A);
    private const int DxgiErrorDeviceRemoved =
        unchecked((int)0x887A0005);
    private const int DxgiErrorDeviceHung =
        unchecked((int)0x887A0006);
    private const int DxgiErrorDeviceReset =
        unchecked((int)0x887A0007);
    private const int DxgiErrorDriverInternal =
        unchecked((int)0x887A0020);
    private const Format QualityIntermediateFormat =
        Format.R11G11B10_Float;

    private static readonly FeatureLevel[] CaptureFeatureLevels =
    [
        FeatureLevel.Level_11_1,
        FeatureLevel.Level_11_0
    ];

    private readonly object _sync = new();
    private readonly int _outputWidth;
    private readonly int _outputHeight;
    private readonly int _qualityIntermediateWidth;
    private readonly int _qualityIntermediateHeight;
    private readonly int _qualityResolvedWidth;
    private readonly int _qualityResolvedHeight;
    private readonly double _outputIntervalMilliseconds;
    private readonly UpscaleConfiguration _configuration;
    private readonly UpscalingModel _effectiveModel;
    private readonly bool _usesCpuSynchronisedCaptureInterop;
    private readonly bool _isNvidiaAdapter;
    private readonly bool _usesNvidiaReadbackInterop;
    private readonly IDXGIFactory4 _factory;
    private readonly ID3D12Device _device;
    private readonly ID3D12CommandQueue _commandQueue;
    private readonly ID3D11Device _captureDevice;
    private int _capturePressureSamples;
    private int _captureBoostSamples;
    private int _captureBoostCooldown;
    private double _baselineCaptureRate;
    private double _baselineSourceRate;
    private readonly ID3D11DeviceContext _captureContext;
    private readonly ID3D11DeviceContext4? _captureContext4;
    private readonly ID3D11Fence? _captureFence;
    private readonly ID3D11Query? _captureCompletionQuery;
    private readonly IDXGISwapChain3 _swapChain;
    private readonly nint _frameLatencyWaitableObject;
    private bool _recoveringFrameSlots;
    private bool _sourceFrameSlotReserved;
    private readonly ID3D12DescriptorHeap _renderTargetHeap;
    private readonly ID3D12DescriptorHeap _shaderResourceHeap;
    private readonly ID3D12Resource[] _backBuffers = new ID3D12Resource[BufferCount];
    private readonly ID3D12CommandAllocator[] _commandAllocators =
        new ID3D12CommandAllocator[BufferCount];
    private readonly ID3D12CommandAllocator? _historyCommandAllocator;
    private readonly ulong[] _frameFenceValues = new ulong[BufferCount];
    private readonly ID3D12GraphicsCommandList _commandList;
    private readonly ID3D12GraphicsCommandList? _historyCommandList;
    private readonly ID3D12RootSignature _rootSignature;
    private readonly ID3D12PipelineState _pipelineState;
    private readonly ID3D12PipelineState? _sameAspectPipeline;
    private readonly ID3D12PipelineState? _qualityTemporalPipelineState;
    private readonly ID3D12PipelineState? _qualityPostSpatialPipelineState;
    private readonly ID3D12PipelineState? _directPresentPipelineState;
    private readonly ID3D12PipelineState? _presentPipelineState;
    private readonly ID3D12PipelineState? _frameGenerationPipelineState;
    private readonly ID3D12PipelineState? _motionEstimatePipelineState;
    private readonly ID3D12PipelineState? _motionFilterPipelineState;
    private readonly ID3D12PipelineState? _motionCoarsePipelineState;
    private readonly ID3D12Resource? _motionCoarseTexture;
    private readonly int _motionCoarseWidth;
    private readonly int _motionCoarseHeight;
    private readonly ID3D12PipelineState? _lumaDownsamplePipelineState;
    private readonly ID3D12Resource? _lumaPyramidCurrentTexture;
    private readonly ID3D12Resource? _lumaPyramidPreviousTexture;
    private readonly ID3D12CommandAllocator? _upscaleCommandAllocator;
    private readonly bool _frameGenerationConfigured;
    private readonly float _stretchToFill;
    private readonly bool _vblankPaced;
    private readonly ID3D12QueryHeap? _timestampHeap;
    private readonly ID3D12Resource? _timestampReadback;
    private readonly double _timestampMillisecondsPerTick;
    private ulong _previousCaptureFence;
    private int _resolvedTimestampMask;
    private int _generatedTimestampCount;
    private bool _fullCycleSubmitted;
    private bool _upscaleWroteBackBuffer;

    private readonly bool _fuseQualityPasses;
    private readonly ID3D12Resource? _upscaledCurrentTexture;
    private readonly ID3D12Resource? _upscaledPreviousTexture;
    private readonly ID3D12Fence _fence;

    private readonly ID3D12Fence? _interopFence;
    private ulong _interopFenceValue;
    private ulong _bridgeReleaseInteropValue;
    private readonly AutoResetEvent _fenceEvent = new(false);
    private readonly nint _pacingTimer;
    private long _pacingLeadTicks;
    private AutoResetEvent? _captureWakeEvent;
    private Func<bool>? _shouldInterrupt;
    private readonly uint _renderTargetDescriptorSize;
    private readonly uint _shaderResourceDescriptorSize;
    private readonly CpuDescriptorHandle _renderTargetStart;
    private readonly GpuDescriptorHandle _shaderResourceStart;
    private readonly bool _tearingSupported;
    private ID3D12Resource? _captureBridgeTexture;
    private ID3D11Texture2D? _captureBridgeTexture11;
    private ID3D11Texture2D? _nvidiaReadbackTexture;
    private ID3D12Resource? _nvidiaInputTexture;
    private ID3D12Resource? _nvidiaUploadBuffer;
    private uint _nvidiaUploadRowPitch;
    private nint _nvidiaUploadAddress;
    private nint _timestampAddress;
    private int _captureBridgeWidth;
    private int _captureBridgeHeight;
    private Format _captureBridgeFormat;
    private readonly ID3D12Resource? _motionVectorTexture;
    private readonly ID3D12Resource? _motionVectorFilteredTexture;
    private readonly int _motionVectorWidth;
    private readonly int _motionVectorHeight;
    private bool _motionPending;
    private ulong _upscaleFenceValue;
    private CaptureRegion _historyRegion;
    private float _spatialGain;
    private System.Numerics.Vector2 _captureTexel;
    private readonly System.Numerics.Vector2 _outputTexel;
    private readonly System.Numerics.Vector2 _resolvedTexel;
    private float _reconstructionStrength;
    private float _qualityGain;
    private float _postSpatialGain;
    private bool _upscaledHistoryValid;
    private bool _upscaledParityOdd;
    private bool _lumaParityOdd;
    private bool _lumaHistoryValid;
    private GeneratedFrameBudget _generatedBudget;
    private int _adaptiveGeneratedFrameCount;
    private int _cleanGeneratedIntervals;
    private int _strainedGeneratedIntervals;
    private double _scheduleIntervalMilliseconds;
    private readonly ID3D12Resource? _qualityIntermediateTexture;
    private readonly ID3D12Resource? _qualityHistoryTexture;
    private readonly ID3D12Resource? _qualityResolvedTexture;
    private bool _qualityHistoryValid;
    private bool _qualityParityOdd;
    private ulong _historyFenceValue;
    private ulong _bridgeReadFenceValue;
    private ulong _nextFenceValue = 1;
    private ulong _lastSubmittedFenceValue;
    private long _lastCaptureTimestamp;
    private bool _previousIntervalInterrupted;
    private double _lastCapturedTimeMilliseconds;
    private double _captureIntervalMilliseconds = 16.7;
    private double _lastPipelineWorkMilliseconds;
    private long _lastRealPresentationTimestamp;
    private long _fixedSourceSlot;
    private bool _disposed;

    private sealed class PrecisionPipelineException(Exception cause)
        : Exception("The reduced precision graphics pipeline could not be created.", cause);

    public static GpuUpscaleRenderer Create(nint outputWindow, int width, int height, int refreshRate,
        UpscaleConfiguration configuration)
    {
        try
        {
            return new GpuUpscaleRenderer(outputWindow, width, height, refreshRate, configuration);
        }
        catch (PrecisionPipelineException)
        {
            return new GpuUpscaleRenderer(outputWindow, width, height, refreshRate,
                configuration with { Precision = ComputePrecision.Fp32 });
        }
    }

    public GpuUpscaleRenderer(
        nint outputWindow,
        int outputWidth,
        int outputHeight,
        int refreshRate,
        UpscaleConfiguration configuration)
    {
        bool reducedPipeline = false;
        try
        {
            _outputWidth = outputWidth;
            _outputTexel = new(1f / outputWidth, 1f / outputHeight);
            _outputHeight = outputHeight;
            _outputIntervalMilliseconds =
                1000.0 / Math.Clamp(refreshRate, 24, 1000);
            _configuration = configuration;
            _effectiveModel = configuration.Model;
            _stretchToFill = configuration.StretchToFill ? 1f : 0f;
            _frameGenerationConfigured =
                configuration.IsFrameGenerationEnabled &&
                configuration.GeneratedFrameCount > 0 &&
                configuration.Model != UpscalingModel.CaptureOnly;
            _vblankPaced = configuration.VBlankSync && !_frameGenerationConfigured;
            FixedFrameGeneration = _frameGenerationConfigured && configuration.FixedFrameGeneration;
            if (_frameGenerationConfigured)
            {
                nint pacingTimer =
                    NativeMethods.CreateWaitableTimerEx(
                        nint.Zero,
                        null,
                        CreateWaitableTimerHighResolution,
                        TimerModifyStateAndSynchronise);
                if (pacingTimer == nint.Zero)
                {
                    pacingTimer =
                        NativeMethods.CreateWaitableTimerEx(
                            nint.Zero,
                            null,
                            0,
                            TimerModifyStateAndSynchronise);
                }
                _pacingTimer = pacingTimer;
            }
            double intermediateScale =
                configuration.Scaling.ScaleFactor is double sourceScale
                    ? Math.Clamp(
                        Math.Sqrt(sourceScale),
                        0.72,
                        0.9)
                    : 0.86;
            _qualityIntermediateWidth = Math.Max(
                1,
                (int)Math.Round(outputWidth * intermediateScale));
            _qualityIntermediateHeight = Math.Max(
                1,
                (int)Math.Round(outputHeight * intermediateScale));

            _factory = CreateDXGIFactory1<IDXGIFactory4>();
            using IDXGIAdapter1 adapter =
                GraphicsAdapterCatalog.OpenAdapter(_factory, configuration.GraphicsAdapter);

            D3D12CreateDevice(
                adapter,
                FeatureLevel.Level_11_0,
                out ID3D12Device? device).CheckError();
            _device = device
                ?? throw new InvalidOperationException("Direct3D 12 did not return a graphics device.");

            AdapterDescription1 adapterDescription = adapter.Description1;
            AdapterName = adapterDescription.Description.TrimEnd('\0');
            _isNvidiaAdapter =
                adapterDescription.VendorId == 0x10DE;
            LinkedNodeCount = checked((int)_device.NodeCount);
            FeatureLevel = _device.CheckMaxSupportedFeatureLevel();

            int captureDeviceResult = NativeD3D11CreateDevice(
                adapter.NativePointer,
                DriverType.Unknown,
                nint.Zero,
                DeviceCreationFlags.BgraSupport,
                CaptureFeatureLevels,
                (uint)CaptureFeatureLevels.Length,
                SdkVersion,
                out nint captureDevicePointer,
                out _,
                out nint captureContextPointer);
            Marshal.ThrowExceptionForHR(captureDeviceResult);
            _captureDevice = new ID3D11Device(captureDevicePointer);
            _captureContext = new ID3D11DeviceContext(captureContextPointer);
            _captureContext4 = _captureContext.QueryInterfaceOrNull<ID3D11DeviceContext4>();
            WinRtDevice = WinRtDirect3DInterop.CreateCaptureDevice(_captureDevice);

            bool forceNvidiaReadback =
                AppContext.TryGetSwitch(
                    NvidiaReadbackInteropSwitch,
                    out bool nvidiaReadbackSwitch) &&
                nvidiaReadbackSwitch;
            _usesNvidiaReadbackInterop =
                _isNvidiaAdapter &&
                (forceNvidiaReadback ||
                 !ProbeD3D11SharedBridgeSupport());
            _qualityResolvedWidth =
                _usesNvidiaReadbackInterop
                    ? _qualityIntermediateWidth
                    : _outputWidth;
            _qualityResolvedHeight =
                _usesNvidiaReadbackInterop
                    ? _qualityIntermediateHeight
                    : _outputHeight;

            _resolvedTexel = new(1f / _qualityResolvedWidth, 1f / _qualityResolvedHeight);
            _fuseQualityPasses =
                _effectiveModel == UpscalingModel.Quality &&
                _qualityResolvedWidth == _outputWidth &&
                _qualityResolvedHeight == _outputHeight;
            _usesCpuSynchronisedCaptureInterop =
                _captureContext4 is null || _usesNvidiaReadbackInterop ||
                (AppContext.TryGetSwitch(
                     SerialisedCaptureInteropSwitch,
                     out bool forceSerialisedCaptureInterop) &&
                 forceSerialisedCaptureInterop);
            bool preferHighPriority = FixedFrameGeneration || !_usesCpuSynchronisedCaptureInterop;
            try
            {
                _commandQueue = _device.CreateCommandQueue(
                    new CommandQueueDescription(CommandListType.Direct,
                        preferHighPriority ? CommandQueuePriority.High : CommandQueuePriority.Normal));
            }
            catch (SharpGen.Runtime.SharpGenException) when (
                preferHighPriority && GetDeviceRemovedReason(_device) == 0)
            {
                _commandQueue = _device.CreateCommandQueue(
                    new CommandQueueDescription(CommandListType.Direct, CommandQueuePriority.Normal));
            }

            if (configuration.WriteDiagnosticsLog ||
                (_frameGenerationConfigured && !FixedFrameGeneration))
            {
                try
                {
                    _timestampHeap = _device.CreateQueryHeap<ID3D12QueryHeap>(
                        new QueryHeapDescription(
                            QueryHeapType.Timestamp,
                            TimestampSlotCount));
                    _timestampReadback = _device.CreateCommittedResource(
                        HeapType.Readback,
                        ResourceDescription.Buffer(
                            (ulong)(TimestampSlotCount * sizeof(ulong))),
                        ResourceStates.CopyDest);
                    _commandQueue.GetTimestampFrequency(
                        out ulong timestampFrequency);
                    _timestampMillisecondsPerTick =
                        timestampFrequency > 0
                            ? 1000.0 / timestampFrequency
                            : 0.0;
                }
                catch
                {
                    _timestampReadback?.Dispose();
                    _timestampHeap?.Dispose();
                    _timestampHeap = null;
                    _timestampReadback = null;
                    _timestampMillisecondsPerTick = 0.0;
                }
            }

            FeatureDataD3D12Options options = _device.Options;
            bool supportsFp16 =
                (options.MinPrecisionSupport &
                 Vortice.Direct3D12.ShaderMinPrecisionSupport.Bit16) != 0;
            bool amd = adapterDescription.VendorId == 0x1002;
            bool nativeFp16 = configuration.Precision != ComputePrecision.Fp32 && supportsFp16 &&
                ((amd && AdapterName.Contains("Vega", StringComparison.OrdinalIgnoreCase)) || SupportsNativeFp16());
            bool useFp16 = configuration.Precision switch
            {
                ComputePrecision.Fp16 => supportsFp16,
                ComputePrecision.Auto => supportsFp16 && nativeFp16,
                _ => false
            };
            bool mixedPrecision = useFp16 && (amd || !nativeFp16);
            EffectivePrecision = mixedPrecision ? "FP16 pairs / FP32 controls" :
                useFp16 ? "FP16 minimum precision" : "FP32";

            using (IDXGIFactory5? factory5 = _factory.QueryInterfaceOrNull<IDXGIFactory5>())
                _tearingSupported = factory5?.PresentAllowTearing == true;

            SwapChainFlags swapChainFlags =
                SwapChainFlags.FrameLatencyWaitableObject |
                (_tearingSupported
                    ? SwapChainFlags.AllowTearing
                    : SwapChainFlags.None);
            SwapChainDescription1 swapChainDescription = new(
                (uint)outputWidth,
                (uint)outputHeight,
                Format.B8G8R8A8_UNorm,
                false,
                Usage.RenderTargetOutput,
                BufferCount,
                Scaling.Stretch,
                SwapEffect.FlipDiscard,
                AlphaMode.Ignore,
                swapChainFlags);

            IDXGISwapChain1 CreateSwapChain(SwapChainDescription1 description) =>
                _factory.CreateSwapChainForHwnd(_commandQueue, outputWindow, description, null, null);
            IDXGISwapChain1 OpenSwapChain()
            {
                try
                {
                    return CreateSwapChain(swapChainDescription);
                }
                catch (SharpGen.Runtime.SharpGenException) when (GetDeviceRemovedReason(_device) == 0)
                {
                    swapChainDescription.Flags = SwapChainFlags.None;
                    return CreateSwapChain(swapChainDescription);
                }
            }

            using IDXGISwapChain1 baseSwapChain = OpenSwapChain();
            if (swapChainDescription.Flags == SwapChainFlags.None)
                _tearingSupported = false;
            _swapChain = baseSwapChain.QueryInterface<IDXGISwapChain3>();
            if ((swapChainDescription.Flags & SwapChainFlags.FrameLatencyWaitableObject) != 0)
            {
                try
                {
                    _swapChain.MaximumFrameLatency = _frameGenerationConfigured && !FixedFrameGeneration ? 2u : 1u;
                    _frameLatencyWaitableObject = _swapChain.FrameLatencyWaitableObject;
                }
                catch (SharpGen.Runtime.SharpGenException) when (GetDeviceRemovedReason(_device) == 0)
                {
                    _frameLatencyWaitableObject = nint.Zero;
                }
            }
            _renderTargetHeap = _device.CreateDescriptorHeap(
                new DescriptorHeapDescription(
                    DescriptorHeapType.RenderTargetView,
                    BufferCount + 11));
            _shaderResourceHeap = _device.CreateDescriptorHeap(
                new DescriptorHeapDescription(
                    DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView,
                    ShaderResourceDescriptorCount,
                    DescriptorHeapFlags.ShaderVisible));
            _renderTargetDescriptorSize =
                _device.GetDescriptorHandleIncrementSize(DescriptorHeapType.RenderTargetView);
            _shaderResourceDescriptorSize =
                _device.GetDescriptorHandleIncrementSize(
                    DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView);

            _shaderResourceStart = _shaderResourceHeap.GetGPUDescriptorHandleForHeapStart();
            _renderTargetStart = _renderTargetHeap.GetCPUDescriptorHandleForHeapStart();
            CpuDescriptorHandle renderTargetStart = _renderTargetStart;
            for (int index = 0; index < BufferCount; index++)
            {
                _backBuffers[index] = _swapChain.GetBuffer<ID3D12Resource>((uint)index);
                CpuDescriptorHandle renderTarget =
                    new(renderTargetStart, index, _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(_backBuffers[index], null, renderTarget);
                _commandAllocators[index] =
                    _device.CreateCommandAllocator(CommandListType.Direct);
            }
            if (_frameGenerationConfigured)
            {

                ResourceDescription upscaledRenderDescription =
                    ResourceDescription.Texture2D(
                        Format.B8G8R8A8_UNorm,
                        (uint)outputWidth,
                        (uint)outputHeight,
                        1,
                        1,
                        1,
                        0,
                        ResourceFlags.AllowRenderTarget);
                _upscaledCurrentTexture =
                    _device.CreateCommittedResource(
                        HeapType.Default,
                        upscaledRenderDescription,
                        ResourceStates.PixelShaderResource);

                _upscaledPreviousTexture =
                    _device.CreateCommittedResource(
                        HeapType.Default,
                        upscaledRenderDescription,
                        ResourceStates.PixelShaderResource);
                _motionVectorWidth = Math.Max(
                    1,
                    (outputWidth + MotionVectorDownscale - 1) /
                    MotionVectorDownscale);
                _motionVectorHeight = Math.Max(
                    1,
                    (outputHeight + MotionVectorDownscale - 1) /
                    MotionVectorDownscale);
                ResourceDescription motionDescription =
                    ResourceDescription.Texture2D(
                        MotionSearchFormat,
                        (uint)_motionVectorWidth,
                        (uint)_motionVectorHeight,
                        1,
                        1,
                        1,
                        0,
                        ResourceFlags.AllowRenderTarget);
                _motionVectorTexture = _device.CreateCommittedResource(
                    HeapType.Default,
                    motionDescription,
                    ResourceStates.PixelShaderResource);
                motionDescription.Format = MotionVectorFormat;
                _motionVectorFilteredTexture = _device.CreateCommittedResource(
                    HeapType.Default,
                    motionDescription,
                    ResourceStates.PixelShaderResource);
                _motionCoarseWidth = Math.Max(
                    1,
                    (outputWidth + MotionCoarseDownscale - 1) /
                    MotionCoarseDownscale);
                _motionCoarseHeight = Math.Max(
                    1,
                    (outputHeight + MotionCoarseDownscale - 1) /
                    MotionCoarseDownscale);
                _motionCoarseTexture = _device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Texture2D(
                        MotionSearchFormat,
                        (uint)_motionCoarseWidth,
                        (uint)_motionCoarseHeight,
                        1,
                        1,
                        1,
                        0,
                        ResourceFlags.AllowRenderTarget),
                    ResourceStates.PixelShaderResource);
                CpuDescriptorHandle motionCoarseRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 10,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _motionCoarseTexture,
                    null,
                    motionCoarseRenderTarget);
                CpuDescriptorHandle motionRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 2,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _motionVectorTexture,
                    null,
                    motionRenderTarget);
                CpuDescriptorHandle motionFilteredRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 3,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _motionVectorFilteredTexture,
                    null,
                    motionFilteredRenderTarget);
                CpuDescriptorHandle upscaledRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 4,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _upscaledCurrentTexture,
                    null,
                    upscaledRenderTarget);
                CpuDescriptorHandle upscaledSwappedRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 8,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _upscaledPreviousTexture,
                    null,
                    upscaledSwappedRenderTarget);

                ResourceDescription lumaPyramidDescription =
                    ResourceDescription.Texture2D(
                        LumaPyramidFormat,
                        (uint)_motionVectorWidth,
                        (uint)_motionVectorHeight,
                        1,
                        1,
                        1,
                        0,
                        ResourceFlags.AllowRenderTarget);
                _lumaPyramidCurrentTexture =
                    _device.CreateCommittedResource(
                        HeapType.Default,
                        lumaPyramidDescription,
                        ResourceStates.PixelShaderResource);
                _lumaPyramidPreviousTexture =
                    _device.CreateCommittedResource(
                        HeapType.Default,
                        lumaPyramidDescription,
                        ResourceStates.PixelShaderResource);
                CpuDescriptorHandle lumaCurrentRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 6,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _lumaPyramidCurrentTexture,
                    null,
                    lumaCurrentRenderTarget);
                CpuDescriptorHandle lumaPreviousRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 7,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _lumaPyramidPreviousTexture,
                    null,
                    lumaPreviousRenderTarget);
            }
            if (_effectiveModel == UpscalingModel.Quality)
            {
                if (!_fuseQualityPasses)
                {
                    _qualityIntermediateTexture =
                        _device.CreateCommittedResource(
                            HeapType.Default,
                            ResourceDescription.Texture2D(
                                QualityIntermediateFormat,
                                (uint)_qualityIntermediateWidth,
                                (uint)_qualityIntermediateHeight,
                                1,
                                1,
                                1,
                                0,
                                ResourceFlags.AllowRenderTarget),
                            ResourceStates.PixelShaderResource);
                    CpuDescriptorHandle qualityRenderTarget = new(
                        renderTargetStart,
                        BufferCount,
                        _renderTargetDescriptorSize);
                    _device.CreateRenderTargetView(
                        _qualityIntermediateTexture,
                        null,
                        qualityRenderTarget);
                }

                _qualityHistoryTexture =
                    _device.CreateCommittedResource(
                        HeapType.Default,
                        ResourceDescription.Texture2D(
                            QualityIntermediateFormat,
                            (uint)_qualityResolvedWidth,
                            (uint)_qualityResolvedHeight,
                            1,
                            1,
                            1,
                            0,
                            ResourceFlags.AllowRenderTarget),
                        ResourceStates.PixelShaderResource);
                _qualityResolvedTexture =
                    _device.CreateCommittedResource(
                        HeapType.Default,
                        ResourceDescription.Texture2D(
                            QualityIntermediateFormat,
                            (uint)_qualityResolvedWidth,
                            (uint)_qualityResolvedHeight,
                            1,
                            1,
                            1,
                            0,
                            ResourceFlags.AllowRenderTarget),
                        ResourceStates.PixelShaderResource);

                CpuDescriptorHandle qualityResolvedRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 1,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _qualityResolvedTexture,
                    null,
                    qualityResolvedRenderTarget);
                CpuDescriptorHandle qualityHistoryRenderTarget = new(
                    renderTargetStart,
                    BufferCount + 9,
                    _renderTargetDescriptorSize);
                _device.CreateRenderTargetView(
                    _qualityHistoryTexture,
                    null,
                    qualityHistoryRenderTarget);
            }

            if (_frameGenerationConfigured)
            {
                _upscaleCommandAllocator =
                    _device.CreateCommandAllocator(CommandListType.Direct);
            }
            _commandList = _device.CreateCommandList<ID3D12GraphicsCommandList>(
                CommandListType.Direct,
                _commandAllocators[0]);
            _commandList.Close();
            if (_usesNvidiaReadbackInterop)
            {
                _historyCommandAllocator = _device.CreateCommandAllocator(CommandListType.Direct);
                _historyCommandList = _device.CreateCommandList<ID3D12GraphicsCommandList>(
                    CommandListType.Direct, _historyCommandAllocator);
                _historyCommandList.Close();
            }
            _fence = _device.CreateFence(
                0,
                Vortice.Direct3D12.FenceFlags.None);
            if (!_usesCpuSynchronisedCaptureInterop)
            {
                try
                {
                    _interopFence = _device.CreateFence(
                        0,
                        Vortice.Direct3D12.FenceFlags.Shared);
                    nint sharedFenceHandle = _device.CreateSharedHandle(
                        _interopFence,
                        null,
                        null!);
                    try
                    {
                        using ID3D11Device5 captureDevice5 =
                            _captureDevice.QueryInterface<ID3D11Device5>();
                        _captureFence =
                            captureDevice5.OpenSharedFence<ID3D11Fence>(
                                sharedFenceHandle);
                    }
                    finally
                    {
                        NativeMethods.CloseHandle(sharedFenceHandle);
                    }
                }
                catch (SharpGen.Runtime.SharpGenException) when (GetDeviceRemovedReason(_device) == 0)
                {
                    _interopFence?.Dispose();
                    _interopFence = null;
                    _usesCpuSynchronisedCaptureInterop = true;
                }
            }
            if (_usesCpuSynchronisedCaptureInterop)
            {
                _captureCompletionQuery = _captureDevice.CreateQuery(
                    new QueryDescription(Vortice.Direct3D11.QueryType.Event));
            }
            RootSignatureDescription rootSignatureDescription = new(
                RootSignatureFlags.AllowInputAssemblerInputLayout |
                RootSignatureFlags.DenyHullShaderRootAccess |
                RootSignatureFlags.DenyDomainShaderRootAccess |
                RootSignatureFlags.DenyGeometryShaderRootAccess,
                [
                    new RootParameter(
                        new RootConstants(0, 0, 13),
                        ShaderVisibility.Pixel),
                    new RootParameter(
                        new RootDescriptorTable(
                            new DescriptorRange(
                                DescriptorRangeType.ShaderResourceView,
                                2,
                                0)),
                        ShaderVisibility.Pixel),
                    new RootParameter(
                        new RootDescriptorTable(
                            new DescriptorRange(
                                DescriptorRangeType.ShaderResourceView,
                                1,
                                2)),
                        ShaderVisibility.Pixel)
                ],
                [
                    new StaticSamplerDescription(
                        Vortice.Direct3D12.SamplerDescription.LinearClamp,
                        ShaderVisibility.Pixel,
                        0,
                        0)
                ]);
            _rootSignature = _device.CreateRootSignature(
                in rootSignatureDescription,
                RootSignatureVersion.Version1);

            string shaderDefines = string.Empty;
            string pixelEntry = _fuseQualityPasses ? "PSQualitySingle" :
                _effectiveModel == UpscalingModel.CaptureOnly ? "PSPassthrough" : "PSPerformance";
            ReadOnlyMemory<byte> CompilePrimaryShader(string defines) =>
                CompileShader(defines, pixelEntry);

            ReadOnlyMemory<byte> pixelBytecode;
            if (useFp16)
            {
                string reducedPrecisionDefines = "#define USE_FP16 1\n" +
                    (mixedPrecision ? "#define MIXED_PRECISION 1\n" : "");
                try
                {
                    pixelBytecode = CompilePrimaryShader(reducedPrecisionDefines);
                    shaderDefines = reducedPrecisionDefines;
                    reducedPipeline = true;
                }
                catch
                {
                    EffectivePrecision = "FP32";
                    pixelBytecode = CompilePrimaryShader(shaderDefines);
                }
            }
            else
            {
                pixelBytecode = CompilePrimaryShader(shaderDefines);
            }
            ReadOnlyMemory<byte> vertexBytecode = CompileShader(shaderDefines,
                "VSMain");

            GraphicsPipelineStateDescription pipelineDescription = new()
            {
                RootSignature = _rootSignature,
                VertexShader = vertexBytecode,
                PixelShader = pixelBytecode,
                BlendState = Vortice.Direct3D12.BlendDescription.Opaque,
                RasterizerState = Vortice.Direct3D12.RasterizerDescription.CullNone,
                DepthStencilState = Vortice.Direct3D12.DepthStencilDescription.None,
                SampleMask = uint.MaxValue,
                PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
                RenderTargetFormats =
                [
                    _effectiveModel == UpscalingModel.Quality
                        ? QualityIntermediateFormat
                        : Format.B8G8R8A8_UNorm
                ],
                DepthStencilFormat = Format.Unknown,
                SampleDescription = SampleDescription.Default
            };
            if (_fuseQualityPasses)
                pipelineDescription.RenderTargetFormats =
                    [QualityIntermediateFormat, Format.B8G8R8A8_UNorm];
            _pipelineState =
                _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);
            if (_fuseQualityPasses || _effectiveModel == UpscalingModel.Performance)
            {
                try
                {
                    pipelineDescription.PixelShader =
                        CompilePrimaryShader("#define SAME_ASPECT 1\n" + shaderDefines);
                    _sameAspectPipeline =
                        _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);
                }
                catch
                {
                    _sameAspectPipeline = null;
                }
            }
            if (_effectiveModel == UpscalingModel.Quality && !_fuseQualityPasses)
            {
                ReadOnlyMemory<byte> qualityTemporalBytecode = CompileShader(shaderDefines,
                    "PSQualityTemporalResolveSingle");
                pipelineDescription.PixelShader = qualityTemporalBytecode;

                pipelineDescription.RenderTargetFormats = [QualityIntermediateFormat];
                _qualityTemporalPipelineState =
                    _device.CreateGraphicsPipelineState<ID3D12PipelineState>(
                        pipelineDescription);

                pipelineDescription.PixelShader = _usesNvidiaReadbackInterop
                    ? pixelBytecode
                    : CompileShader(shaderDefines, "PSQualityPostSpatial");
                pipelineDescription.RenderTargetFormats =
                    [Format.B8G8R8A8_UNorm];
                _qualityPostSpatialPipelineState =
                    _device.CreateGraphicsPipelineState<ID3D12PipelineState>(
                        pipelineDescription);
            }
            if (_frameGenerationConfigured &&
                (_effectiveModel == UpscalingModel.Performance || _fuseQualityPasses))
            {
                try
                {
                    pipelineDescription.PixelShader = CompileShader(shaderDefines,
                        _fuseQualityPasses ? "PSQualityDirect" : "PSPerformanceDual");
                    pipelineDescription.RenderTargetFormats = _fuseQualityPasses
                        ? [QualityIntermediateFormat, Format.B8G8R8A8_UNorm, Format.B8G8R8A8_UNorm]
                        : [Format.B8G8R8A8_UNorm, Format.B8G8R8A8_UNorm];
                    _directPresentPipelineState =
                        _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);
                }
                catch
                {
                    _directPresentPipelineState = null;
                }
            }

            if (_frameGenerationConfigured)
            {
                bool useLiteFrameBlend = configuration.LiteFrameGeneration;
                ReadOnlyMemory<byte> frameGenerationBytecode = CompileShader("#define FRAME_BLEND_PASS 1\n" +
                    (useLiteFrameBlend ? "#define FG_LITE 1\n" : "") + shaderDefines,
                    "PSFrameBlend");
                pipelineDescription.PixelShader = frameGenerationBytecode;
                pipelineDescription.RenderTargetFormats =
                    [Format.B8G8R8A8_UNorm];
                _frameGenerationPipelineState =
                    _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);

                FeatureDataArchitecture architecture = default;
                bool useAmdPresentShader = amd && FixedFrameGeneration && RequestedExtraFrames == 3;
                if ((adapterDescription.VendorId == 0x8086 || useAmdPresentShader) &&
                    _device.CheckFeatureSupport(Vortice.Direct3D12.Feature.Architecture, ref architecture) &&
                    architecture.Uma)
                {
                    try
                    {
                        pipelineDescription.PixelShader = CompileShader(shaderDefines, "PSPresent");
                        _presentPipelineState =
                            _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);
                    }
                    catch
                    {
                        _presentPipelineState = null;
                    }
                }

                ReadOnlyMemory<byte> motionEstimateBytecode = CompileShader(shaderDefines,
                    "PSMotionEstimate");
                pipelineDescription.PixelShader = motionEstimateBytecode;
                pipelineDescription.RenderTargetFormats =
                    [MotionSearchFormat];
                _motionEstimatePipelineState =
                    _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);

                ReadOnlyMemory<byte> motionCoarseBytecode = CompileShader(shaderDefines,
                    "PSMotionCoarse");
                pipelineDescription.PixelShader = motionCoarseBytecode;
                pipelineDescription.RenderTargetFormats =
                    [MotionSearchFormat];
                _motionCoarsePipelineState =
                    _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);

                ReadOnlyMemory<byte> motionFilterBytecode = CompileShader(shaderDefines,
                    "PSMotionFilter");
                pipelineDescription.PixelShader = motionFilterBytecode;
                pipelineDescription.RenderTargetFormats = [MotionVectorFormat];
                _motionFilterPipelineState =
                    _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);

                ReadOnlyMemory<byte> lumaDownsampleBytecode = CompileShader(shaderDefines,
                    "PSDownsampleLuma");
                pipelineDescription.PixelShader = lumaDownsampleBytecode;
                pipelineDescription.RenderTargetFormats =
                    [LumaPyramidFormat];
                _lumaDownsamplePipelineState =
                    _device.CreateGraphicsPipelineState<ID3D12PipelineState>(pipelineDescription);
            }

        }
        catch (Exception exception)
        {
            ReleaseGraphicsResources();
            if (reducedPipeline && exception is not OutOfMemoryException)
                throw new PrecisionPipelineException(exception);
            throw;
        }
    }

    public WinRtDirect3DDevice WinRtDevice { get; }
    public FeatureLevel FeatureLevel { get; }
    public string AdapterName { get; }
    public int LinkedNodeCount { get; }
    public string EffectivePrecision { get; private set; }
    public int OutputWidth => _outputWidth;
    public int OutputHeight => _outputHeight;

    public string DescribeGpuFailure(Exception exception)
    {
        int d3d12Reason = GetDeviceRemovedReason(_device);
        int d3d11Reason = GetDeviceRemovedReason(_captureDevice);
        int reason = IsDeviceLossCode(d3d12Reason)
            ? d3d12Reason
            : IsDeviceLossCode(d3d11Reason)
                ? d3d11Reason
                : exception.HResult;
        if (!IsDeviceLossCode(reason))
            return exception.Message;

        string reasonText = reason switch
        {
            DxgiErrorDeviceHung =>
                "the GPU stopped responding while processing commands",
            DxgiErrorDeviceReset =>
                "Windows reset the graphics device",
            DxgiErrorDriverInternal =>
                "the graphics driver reported an internal error",
            _ =>
                "the graphics device or its driver was restarted"
        };
        string recovery =
            _usesNvidiaReadbackInterop
                ? "NVIDIA readback was active. Restart Windows after a GPU reset. If the problem persists, update the graphics driver."
                : "Set Precision to Automatic and try again. If the problem persists, update the graphics driver. If the GPU is missing from the list, restart Windows.";
        return
            $"Capture on {AdapterName} failed because {reasonText} (0x{unchecked((uint)reason):X8}). {recovery}";
    }

    public string BackendDescription
    {
        get
        {
            string nodeDescription = LinkedNodeCount > 1
                ? $" | {LinkedNodeCount} linked nodes"
                : string.Empty;
            return
                $"Direct3D 12 | {AdapterName}{nodeDescription} | {EffectivePrecision} | " +
                (_effectiveModel switch
                {
                    UpscalingModel.Quality => "spatial + temporal + detail refinement quality",
                    UpscalingModel.CaptureOnly => "capture only",
                    _ => "edge-adaptive performance"
                }) +
                (_usesNvidiaReadbackInterop
                    ? " | NVIDIA staging interop"
                    : _isNvidiaAdapter
                    ? " | NVIDIA shared-texture interop"
                    : _usesCpuSynchronisedCaptureInterop
                    ? " | compatibility mode"
                    : string.Empty);
        }
    }

    internal bool TryPrepareCapture() =>
        !_vblankPaced || _effectiveModel != UpscalingModel.Performance || TryReserveSourceFrame();

    private bool TryReserveSourceFrame()
    {
        if (_frameGenerationConfigured || _sourceFrameSlotReserved)
            return true;

        _sourceFrameSlotReserved = WaitForFrameSlot(GetSourceFrameWaitMilliseconds(), null);
        return _sourceFrameSlotReserved;
    }

    public RenderFrameResult Render(
        IDirect3DSurface surface,
        CaptureRegion requestedCaptureRegion,
        TimeSpan? capturedAt,
        double observedCaptureIntervalMilliseconds,
        Func<bool>? newerFrameAvailable = null,
        Func<bool>? captureBacklogged = null,
        double captureArrivalGapMilliseconds = 0,
        double shortCaptureIntervalMilliseconds = 0,
        double deliveryFloorMilliseconds = 0)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            UpdateGpuTimings();
            _resolvedTimestampMask = 0;
            _generatedTimestampCount = 0;
            PacingWaitMilliseconds = 0;
            GpuWaitMilliseconds = 0;
            AttemptedGeneratedFrames = 0;
            RejectedPresents = 0;
            long renderStart = Stopwatch.GetTimestamp();
            bool interrupted = UpdateCaptureInterval(
                capturedAt, observedCaptureIntervalMilliseconds, captureArrivalGapMilliseconds, renderStart);

            long captureTimestampTicks =
                capturedAt is TimeSpan captureStamp
                    ? (long)((captureStamp.TotalSeconds + deliveryFloorMilliseconds * 0.001) *
                             Stopwatch.Frequency)
                    : 0;
            using ID3D11Texture2D currentTexture =
                WinRtDirect3DInterop.GetTexture(surface);
            Texture2DDescription description = currentTexture.Description;
            int sourceWidth = checked((int)description.Width);
            int sourceHeight = checked((int)description.Height);
            CaptureRegion captureRegion =
                requestedCaptureRegion.ClampTo(sourceWidth, sourceHeight);
            bool formatChanged = _captureBridgeFormat != description.Format;
            try
            {
                EnsureCaptureBridge(captureRegion.Width, captureRegion.Height, description.Format);
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Creating the shared D3D11/D3D12 capture texture failed: {exception.Message}",
                    exception);
            }

            if (captureRegion != _historyRegion || interrupted || formatChanged)
            {
                if (captureRegion.Width != _historyRegion.Width || captureRegion.Height != _historyRegion.Height)
                {
                    float sharpness = (float)_configuration.Sharpness;
                    float ratio = MathF.Min(
                        (float)_outputWidth / captureRegion.Width,
                        (float)_outputHeight / captureRegion.Height);
                    float pressure = Math.Clamp((ratio - 1f) * 0.8f, 0f, 1f);
                    float spatial = 0.055f + 0.06f * sharpness;
                    _reconstructionStrength = pressure;
                    _spatialGain = spatial * (1f + pressure * 0.28f);
                    float historyScale = 0.9f + 0.25f * Math.Clamp((ratio - 1f) * 1.5f, 0f, 1f);
                    _qualityGain = (0.07f + 0.10f * sharpness) * historyScale;
                    _postSpatialGain = _usesNvidiaReadbackInterop ? spatial : 0.12f + 0.22f * sharpness;
                }
                _historyRegion = captureRegion;
                _scheduleIntervalMilliseconds = 0;
                _pacingLeadTicks = 0;
                _cleanGeneratedIntervals = 0;
                _strainedGeneratedIntervals = 0;
                _adaptiveGeneratedFrameCount = _configuration.GeneratedFrameCount;
                _generatedBudget = default;
                _qualityHistoryValid = _upscaledHistoryValid = _lumaHistoryValid = false;
            }

            if (!TryReserveSourceFrame())
            {
                LastRenderMilliseconds = _lastPipelineWorkMilliseconds =
                    Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
                return new RenderFrameResult(0, 0, 0, LastRenderMilliseconds);
            }
            bool frameSlotReserved = _sourceFrameSlotReserved;
            _sourceFrameSlotReserved = false;

            long captureCopyStart = Stopwatch.GetTimestamp();
            try
            {
                QueueCaptureCopy(currentTexture, captureRegion, sourceWidth, sourceHeight);
                CaptureCopyMilliseconds =
                    (Stopwatch.GetTimestamp() - captureCopyStart) *
                    1000.0 /
                    Stopwatch.Frequency;
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Copying the captured frame into Direct3D 12 failed: {exception.Message}",
                    exception);
            }

            ID3D12Resource currentResource;
            if (_usesNvidiaReadbackInterop)
            {
                try
                {
                    currentResource = CopyCaptureBridgeToNvidiaInput();
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException(
                        $"Copying the captured frame into the NVIDIA render input failed: {exception.Message}",
                        exception);
                }
            }
            else
            {
                currentResource = _captureBridgeTexture
                    ?? throw new InvalidOperationException(
                        "The shared capture texture is unavailable.");
            }
            int presentedFrames = 0;
            int generatedFrames = 0;
            int droppedGeneratedFrames = 0;
            double newestFrameSubmitMilliseconds;
            bool sourceFramePresented = false;

            if (_adaptiveGeneratedFrameCount <= 0)
            {
                _adaptiveGeneratedFrameCount =
                    _configuration.GeneratedFrameCount;
            }

            int scheduledGeneratedFrames = FixedFrameGeneration
                ? _configuration.GeneratedFrameCount
                : Math.Min(_adaptiveGeneratedFrameCount, _configuration.GeneratedFrameCount);
            if (_frameGenerationConfigured)
            {
                bool resetHistory = !_upscaledHistoryValid ||
                    _lastRealPresentationTimestamp == 0;
                if (!FixedFrameGeneration && !resetHistory && scheduledGeneratedFrames > 0 &&
                    (newerFrameAvailable?.Invoke() == true || captureBacklogged?.Invoke() == true))
                {
                    droppedGeneratedFrames += scheduledGeneratedFrames;
                    scheduledGeneratedFrames = 0;
                }
                _upscaleWroteBackBuffer = _directPresentPipelineState is not null &&
                    (resetHistory || scheduledGeneratedFrames == 0);
                try
                {
                    DrawUpscaleToTexture(
                        currentResource,
                        captureRegion);
                }
                catch (Exception exception)
                {
                    throw new InvalidOperationException(
                        $"Upscaling the captured frame failed: {exception.Message}",
                        exception);
                }
                _upscaledHistoryValid = true;

                if (resetHistory)
                {
                    _fixedSourceSlot = 0;
                    _lumaHistoryValid = false;
                    FrameDrawResult firstResult =
                        PresentUpscaledFrame(frameSlotReserved);
                    frameSlotReserved = false;
                    sourceFramePresented =
                        firstResult == FrameDrawResult.Presented;
                    if (sourceFramePresented)
                        presentedFrames++;
                }
                else if (FixedFrameGeneration)
                {
                    _motionPending = true;
                    int count = scheduledGeneratedFrames;
                    double interval = _captureIntervalMilliseconds / (count + 1);
                    long intervalTicks = GetSlotTimestamp(0, 1, interval);
                    long minimumSpacingTicks = GetSlotTimestamp(0, 1, interval * 0.5);
                    long previous = _fixedSourceSlot == 0 ? _lastRealPresentationTimestamp : _fixedSourceSlot;
                    long slot = previous + intervalTicks;
                    if (captureTimestampTicks > 0)
                    {
                        long target = GetSlotTimestamp(captureTimestampTicks, 1, interval * 0.75);
                        slot = Math.Min(slot, target);
                    }
                    slot = Math.Max(slot, _lastRealPresentationTimestamp + minimumSpacingTicks);
                    int groupIndex = -1;
                    ulong previousGroupFence = 0;
                    if (count > BufferCount && _effectiveModel == UpscalingModel.Performance)
                    {
                        int firstIndex = checked((int)_swapChain.CurrentBackBufferIndex);
                        groupIndex = (firstIndex + count + 1) % BufferCount;
                        previousGroupFence = _frameFenceValues[groupIndex];
                        WaitForFence(previousGroupFence);
                        _commandAllocators[groupIndex].Reset();
                    }
                    try
                    {
                        for (int index = 1; index <= count; index++)
                        {
                            if (DrawGeneratedFrame(1f + GetGeneratedFramePhase(index, count),
                                ref frameSlotReserved, slot, interval, groupIndex) != FrameDrawResult.Presented)
                                break;

                            generatedFrames++;
                            presentedFrames++;
                            slot = Math.Max(slot + intervalTicks, Stopwatch.GetTimestamp() + minimumSpacingTicks);
                        }
                    }
                    finally
                    {
                        if (groupIndex >= 0 && _frameFenceValues[groupIndex] == previousGroupFence)
                            SignalFrameFence(groupIndex);
                    }

                    droppedGeneratedFrames = count - generatedFrames;
                    if (_shouldInterrupt?.Invoke() != true)
                    {
                        _fixedSourceSlot = slot;
                        sourceFramePresented = PresentUpscaledFrame(frameSlotReserved, slot) ==
                            FrameDrawResult.Presented;
                        if (sourceFramePresented)
                            presentedFrames++;
                    }
                }
                else
                {
                    _motionPending = true;
                    bool generatedSlotStarved = false;
                    int lateGeneratedFrames = 0;

                    _scheduleIntervalMilliseconds =
                        _scheduleIntervalMilliseconds <= 0
                            ? _captureIntervalMilliseconds
                            : BlendCaptureInterval(_scheduleIntervalMilliseconds,
                                _captureIntervalMilliseconds, ScheduleFollowWeight);
                    double scheduleSpanMilliseconds = Math.Clamp(
                        _scheduleIntervalMilliseconds,
                        _captureIntervalMilliseconds *
                        ScheduleSpanLowerBound,
                        _captureIntervalMilliseconds *
                        ScheduleSpanUpperBound);
                    double pacingMarginMilliseconds = Math.Clamp(
                        scheduleSpanMilliseconds * 0.06,
                        1.0,
                        3.0);
                    double scheduleReachMilliseconds =
                        Math.Max(
                            scheduleSpanMilliseconds -
                            pacingMarginMilliseconds,
                            1.0);
                    double generatedSlotIntervalMilliseconds =
                        scheduleReachMilliseconds /
                        (scheduledGeneratedFrames + 1.0);

                    long pacingBaseTimestamp =
                        captureTimestampTicks != 0
                            ? captureTimestampTicks
                            : _lastRealPresentationTimestamp;
                    long slotIntervalTicks = (long)Math.Round(
                        generatedSlotIntervalMilliseconds *
                        Stopwatch.Frequency /
                        1000.0);
                    long scheduleStartTimestamp =
                        Stopwatch.GetTimestamp();

                    if (pacingBaseTimestamp > scheduleStartTimestamp ||
                        (captureTimestampTicks == 0 &&
                         pacingBaseTimestamp + slotIntervalTicks <
                             scheduleStartTimestamp))
                    {
                        pacingBaseTimestamp =
                            scheduleStartTimestamp -
                            slotIntervalTicks;
                    }

                    long scheduleEndTimestamp =
                        pacingBaseTimestamp +
                        (long)Math.Round(
                            scheduleReachMilliseconds *
                            Stopwatch.Frequency /
                            1000.0);
                    int targetGeneratedFrames =
                        scheduledGeneratedFrames;
                    long ladderBaseTimestamp = pacingBaseTimestamp;

                    double period = scheduleSpanMilliseconds;
                    if (shortCaptureIntervalMilliseconds > 0)
                        period = Math.Min(period, Math.Max(
                            shortCaptureIntervalMilliseconds,
                            scheduleSpanMilliseconds * 0.5));
                    if (captureTimestampTicks > 0 && period < scheduleSpanMilliseconds)
                        scheduleEndTimestamp = GetSlotTimestamp(pacingBaseTimestamp, 1,
                            period - Math.Clamp(period * 0.06, 1.0, 3.0));
                    double reachableMilliseconds =
                        (scheduleEndTimestamp -
                         scheduleStartTimestamp) *
                        1000.0 /
                        Stopwatch.Frequency;
                    int fittedGeneratedFrames = (int)Math.Floor(
                        reachableMilliseconds / MinimumGeneratedSlotMilliseconds);
                    scheduledGeneratedFrames = _generatedBudget.Limit(
                        Math.Clamp(fittedGeneratedFrames, 0, scheduledGeneratedFrames),
                        reachableMilliseconds, scheduleStartTimestamp);
                    if (scheduledGeneratedFrames > 0)
                    {
                        double idealSlot = period / (scheduledGeneratedFrames + 1.0);
                        double startup = captureTimestampTicks > 0
                            ? Math.Clamp(Stopwatch.GetElapsedTime(pacingBaseTimestamp, scheduleStartTimestamp).TotalMilliseconds,
                                0, idealSlot * 0.25)
                            : 0;
                        generatedSlotIntervalMilliseconds = Math.Min(
                            Math.Max(MinimumGeneratedSlotMilliseconds, idealSlot - startup / scheduledGeneratedFrames),
                            reachableMilliseconds / scheduledGeneratedFrames);
                        ladderBaseTimestamp = GetSlotTimestamp(
                            scheduleStartTimestamp, -1, generatedSlotIntervalMilliseconds);
                        scheduleEndTimestamp = GetSlotTimestamp(
                            scheduleStartTimestamp, scheduledGeneratedFrames, generatedSlotIntervalMilliseconds);
                    }
                    int lastGeneratedSlot = 0;
                    long earliestGeneratedSlot = scheduleStartTimestamp;
                    long minimumSpacingTicks = GetSlotTimestamp(0, 1, generatedSlotIntervalMilliseconds * 0.6);
                    long latestSlot = scheduleEndTimestamp - minimumSpacingTicks;
                    for (int index = 1;
                         index <= scheduledGeneratedFrames;
                         index++)
                    {
                        if (newerFrameAvailable?.Invoke() == true || captureBacklogged?.Invoke() == true)
                        {
                            int cancelled = scheduledGeneratedFrames - index + 1;
                            droppedGeneratedFrames += cancelled;
                            generatedSlotStarved |= cancelled > 1;
                            break;
                        }

                        long slotTimestamp = GetSlotTimestamp(
                            ladderBaseTimestamp,
                            index,
                            generatedSlotIntervalMilliseconds);
                        if (-MillisecondsUntil(slotTimestamp) >
                            GetLateToleranceMilliseconds(
                                generatedSlotIntervalMilliseconds))
                        {
                            droppedGeneratedFrames++;

                            lateGeneratedFrames++;
                            continue;
                        }

                        slotTimestamp = Math.Min(latestSlot, Math.Max(slotTimestamp, earliestGeneratedSlot));
                        float interpolationPhase =
                            1f + GetGeneratedFramePhase(index, scheduledGeneratedFrames);
                        FrameDrawResult generatedResult =
                            DrawGeneratedFrame(
                                interpolationPhase,
                                ref frameSlotReserved,
                                slotTimestamp, generatedSlotIntervalMilliseconds);
                        if (generatedResult ==
                            FrameDrawResult.Presented)
                        {
                            presentedFrames++;
                            generatedFrames++;
                            lastGeneratedSlot = index;
                            if (index < scheduledGeneratedFrames)
                            {
                                long submitted = Stopwatch.GetTimestamp();
                                long spacing = (scheduleEndTimestamp - submitted) / (scheduledGeneratedFrames - index + 1);
                                earliestGeneratedSlot = submitted + Math.Max(minimumSpacingTicks, spacing);
                            }
                        }
                        else
                        {
                            droppedGeneratedFrames++;
                            if (_shouldInterrupt?.Invoke() != true)
                                generatedSlotStarved = true;
                            if (generatedResult == FrameDrawResult.Rejected)
                            {
                                droppedGeneratedFrames += scheduledGeneratedFrames - index;
                                break;
                            }
                        }
                    }

                    if (lateGeneratedFrames > 0 || generatedSlotStarved)
                    {
                        _cleanGeneratedIntervals = 0;
                        _strainedGeneratedIntervals++;
                        if (_strainedGeneratedIntervals >=
                            StrainedIntervalsBeforeLoweringFrameCount)
                        {
                            int reduction = scheduledGeneratedFrames - generatedFrames >= 3 ? 2 : 1;
                            _adaptiveGeneratedFrameCount = Math.Max(1, targetGeneratedFrames - reduction);
                            _strainedGeneratedIntervals = 0;
                        }
                    }
                    else
                    {
                        _strainedGeneratedIntervals = 0;
                        if (targetGeneratedFrames == 0 || generatedFrames != targetGeneratedFrames ||
                            targetGeneratedFrames >= _configuration.GeneratedFrameCount)
                        {
                            _cleanGeneratedIntervals = 0;
                        }
                        else if (++_cleanGeneratedIntervals >= CleanIntervalsBeforeRaisingFrameCount)
                        {
                            _adaptiveGeneratedFrameCount = targetGeneratedFrames + 1;
                            _cleanGeneratedIntervals = 0;
                        }
                    }

                    FrameDrawResult sourceResult =
                        PresentUpscaledFrame(
                            frameSlotReserved,
                            generatedFrames == 0 || newerFrameAvailable?.Invoke() == true ||
                            captureBacklogged?.Invoke() == true
                                ? 0
                                : lastGeneratedSlot == scheduledGeneratedFrames
                                    ? scheduleEndTimestamp
                                    : GetSlotTimestamp(ladderBaseTimestamp,
                                        lastGeneratedSlot + 1, generatedSlotIntervalMilliseconds));
                    frameSlotReserved = false;
                    sourceFramePresented =
                        sourceResult == FrameDrawResult.Presented;
                    if (sourceFramePresented)
                    {
                        presentedFrames++;
                    }
                    else
                    {
                        _lastRealPresentationTimestamp =
                            Stopwatch.GetTimestamp();
                    }
                }

                if (_motionPending)
                {
                    _lumaHistoryValid = false;
                    _motionPending = false;
                }
            }
            else
            {
                _upscaledHistoryValid = false;
                FrameDrawResult sourceResult = Draw(
                    currentResource,
                    captureRegion,
                    frameSlotReserved);
                frameSlotReserved = false;
                sourceFramePresented =
                    sourceResult == FrameDrawResult.Presented;
                if (sourceFramePresented)
                    presentedFrames++;
            }
            newestFrameSubmitMilliseconds = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
            LastRenderMilliseconds = _lastPipelineWorkMilliseconds = newestFrameSubmitMilliseconds;
            if (!sourceFramePresented)
                _upscaledHistoryValid = false;
            _fullCycleSubmitted = sourceFramePresented && generatedFrames == RequestedExtraFrames;
            _previousCaptureFence = _lastSubmittedFenceValue;
            return new RenderFrameResult(
                presentedFrames,
                generatedFrames,
                droppedGeneratedFrames,
                newestFrameSubmitMilliseconds);
        }
    }

    private bool UpdateCaptureInterval(TimeSpan? capturedAt, double observed, double gap, long arrival)
    {
        double timestamp = capturedAt?.TotalMilliseconds ?? 0;
        double interval = timestamp > 0 && _lastCapturedTimeMilliseconds > 0
            ? timestamp - _lastCapturedTimeMilliseconds
            : _lastCaptureTimestamp != 0
                ? Stopwatch.GetElapsedTime(_lastCaptureTimestamp, arrival).TotalMilliseconds
                : 0;
        _lastCapturedTimeMilliseconds = timestamp;
        _lastCaptureTimestamp = arrival;

        double historyTimeout = FixedFrameGeneration
            ? FixedHistoryTimeoutMilliseconds
            : _captureIntervalMilliseconds * 2.5 + 8.0;
        bool interrupted = interval < 0 || gap < 0 ||
            (gap > 0 ? gap : interval) > historyTimeout;
        if (observed is > 0 and < 250)
            _captureIntervalMilliseconds = Math.Max(1.0, observed);
        else if (interval > 0 && (!interrupted || _previousIntervalInterrupted))
            _captureIntervalMilliseconds = BlendCaptureInterval(
                _captureIntervalMilliseconds, Math.Clamp(interval, 1.0, 250.0), 0.65);

        _previousIntervalInterrupted = interrupted;
        return interrupted;
    }

    private static double BlendCaptureInterval(
        double previous,
        double current,
        double currentWeight)
    {
        double relativeChange =
            Math.Abs(current - previous) /
            previous;
        if (relativeChange >= CaptureRateChangeThreshold)
            return current;

        return previous * (1.0 - currentWeight) +
               current * currentWeight;
    }

    private static float GetGeneratedFramePhase(
        int generatedFrameIndex,
        int generatedFrameCount) =>
        Math.Clamp(
            generatedFrameIndex /
            (generatedFrameCount + 1f),
            0.001f,
            0.999f);

    private static long GetSlotTimestamp(
        long baseTimestamp,
        int slotIndex,
        double slotIntervalMilliseconds) =>
        baseTimestamp +
        (long)Math.Round(
            slotIndex *
            slotIntervalMilliseconds *
            Stopwatch.Frequency /
            1000.0);

    private static double MillisecondsUntil(long targetTimestamp) =>
        (targetTimestamp - Stopwatch.GetTimestamp()) *
        1000.0 /
        Stopwatch.Frequency;

    private static double GetLateToleranceMilliseconds(
        double slotIntervalMilliseconds) =>
        Math.Max(slotIntervalMilliseconds * 0.9, 1.0);

    internal void SetCaptureWakeEvent(AutoResetEvent? ready, Func<bool>? shouldInterrupt)
    {
        _captureWakeEvent = ready;
        _shouldInterrupt = shouldInterrupt;
    }

    private unsafe bool WaitForPacingTimer(uint timeout)
    {
        if (_captureWakeEvent is null)
        {
            NativeMethods.WaitForSingleObject(_pacingTimer, timeout);
            return false;
        }

        nint* handles = stackalloc nint[2]
        {
            _captureWakeEvent.SafeWaitHandle.DangerousGetHandle(), _pacingTimer
        };
        return NativeMethods.WaitForMultipleObjects(2, handles, false, timeout) == WaitObject0 &&
            _shouldInterrupt?.Invoke() == true;
    }

    private void WaitForPresentation(long targetTimestamp)
    {
        if (targetTimestamp > 0)
            WaitUntilTimestamp(targetTimestamp);
    }

    private void WaitUntilTimestamp(long targetTimestamp)
    {
        long waitStart = Stopwatch.GetTimestamp();
        long remaining = targetTimestamp - waitStart;
        if (remaining <= 0)
            return;
        long wakeTarget = targetTimestamp - Math.Min(_pacingLeadTicks, remaining / 6);

        WaitUntilTimestampCore(wakeTarget);
        long completed = Stopwatch.GetTimestamp();
        PacingWaitMilliseconds += (completed - waitStart) * 1000.0 / Stopwatch.Frequency;
        long overshoot = completed - wakeTarget;
        if (!_vblankPaced && overshoot >= 0 && overshoot < Stopwatch.Frequency / 1000)
        {
            long sample = Math.Min(overshoot, Stopwatch.Frequency / 2500);
            _pacingLeadTicks += (sample - _pacingLeadTicks) / 8;
        }
    }

    private void WaitUntilTimestampCore(long targetTimestamp)
    {
        while (true)
        {
            if (_shouldInterrupt?.Invoke() == true)
                return;
            long remainingTicks =
                targetTimestamp -
                Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
                return;

            double remainingMilliseconds =
                remainingTicks *
                1000.0 /
                Stopwatch.Frequency;

            if (_pacingTimer != nint.Zero &&
                remainingMilliseconds > PacingSpinThresholdMilliseconds)
            {
                double sleepMilliseconds =
                    remainingMilliseconds -
                    PacingSpinThresholdMilliseconds;
                long dueTime =
                    -(long)Math.Max(
                        1,
                        Math.Ceiling(sleepMilliseconds * 10000.0));
                if (NativeMethods.SetWaitableTimerEx(
                        _pacingTimer,
                        in dueTime,
                        0,
                        nint.Zero,
                        nint.Zero,
                        nint.Zero,
                        0))
                {
                    if (WaitForPacingTimer((uint)Math.Clamp(
                            Math.Ceiling(sleepMilliseconds) + 2.0, 1, 250)))
                        return;
                    continue;
                }
            }

            if (remainingMilliseconds > 2.0)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.SpinWait(24);
            }
        }
    }

    public double LastRenderMilliseconds { get; private set; }
    public double CaptureCopyMilliseconds { get; private set; }
    public double PacingWaitMilliseconds { get; private set; }
    public double GpuWaitMilliseconds { get; private set; }
    public double PipelineWorkMilliseconds =>
        _lastPipelineWorkMilliseconds;
    public int RequestedExtraFrames => _frameGenerationConfigured ? _configuration.GeneratedFrameCount : 0;
    public bool FixedFrameGeneration { get; }
    public bool VblankPaced => _vblankPaced;
    public int AttemptedGeneratedFrames { get; private set; }
    public int RejectedPresents { get; private set; }
    public double GpuUpscaleMilliseconds { get; private set; }
    public double GpuPresentMilliseconds { get; private set; }
    public double GpuMotionMilliseconds { get; private set; }
    public double GpuFullCycleMilliseconds { get; private set; }
    public int GpuGeneratedSamples { get; private set; }
    public double GpuGeneratedTotalMilliseconds { get; private set; }
    public double GpuGeneratedPeakMilliseconds { get; private set; }
    public double GpuGeneratedFrameMilliseconds { get; private set; }

    internal void UpdateCapturePriority(double captureRate, double sourceRate)
    {
        if (!FixedFrameGeneration)
            return;

        if (_captureBoostSamples > 0)
        {
            bool lostPerformance = captureRate < _baselineCaptureRate * 0.9 ||
                sourceRate < _baselineSourceRate * 0.9;
            bool improved = sourceRate >= _baselineSourceRate * 1.03;
            if (!lostPerformance && _captureBoostSamples < 10 &&
                (_captureBoostSamples < 2 || improved))
            {
                _captureBoostSamples++;
                return;
            }

            if (TrySetCapturePriority(1, 0))
            {
                _captureBoostSamples = 0;
                _captureBoostCooldown = lostPerformance || !improved ? 15 : 2;
            }
            return;
        }

        if (_captureBoostCooldown > 0)
        {
            _captureBoostCooldown--;
            return;
        }

        if (sourceRate <= 0 || captureRate - sourceRate < Math.Max(2, captureRate * 0.05))
        {
            _capturePressureSamples = 0;
            return;
        }

        if (++_capturePressureSamples < 2)
            return;

        _capturePressureSamples = 0;
        if (TrySetCapturePriority(0, 1))
        {
            _baselineCaptureRate = captureRate;
            _baselineSourceRate = sourceRate;
            _captureBoostSamples = 1;
        }
        else
            _captureBoostCooldown = 60;
    }

    private bool TrySetCapturePriority(int expected, int priority)
    {
        try
        {
            using var device = _captureDevice.QueryInterfaceOrNull<IDXGIDevice>();
            return device != null && device.GetGPUThreadPriority(out int current).Success &&
                current == expected && device.SetGPUThreadPriority(priority).Success;
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            return false;
        }
    }

    private bool ShouldMeasure(int slot) =>
        (slot & ~1) == GeneratedTimestampSlot ||
        _configuration.WriteDiagnosticsLog;

    private void WriteTimestamp(
        ID3D12GraphicsCommandList commandList,
        int slot)
    {
        if (_timestampHeap is not null && ShouldMeasure(slot))
        {
            commandList.EndQuery(
                _timestampHeap,
                Vortice.Direct3D12.QueryType.Timestamp,
                (uint)slot);
        }
    }

    private void ResolveTimestamps(
        ID3D12GraphicsCommandList commandList,
        int slot,
        int pairs = 1)
    {
        if (_timestampHeap is not null && ShouldMeasure(slot) &&
            _timestampReadback is not null)
        {
            for (int i = 0; i < pairs; i++)
                _resolvedTimestampMask |= 1 << (slot + 2 * i);
            commandList.ResolveQueryData(
                _timestampHeap,
                Vortice.Direct3D12.QueryType.Timestamp,
                (uint)slot,
                (uint)(pairs * 2),
                _timestampReadback,
                (ulong)(slot * sizeof(ulong)));
        }
    }

    private unsafe void UpdateGpuTimings()
    {
        GpuFullCycleMilliseconds = 0;
        GpuGeneratedSamples = 0;
        GpuGeneratedTotalMilliseconds = GpuGeneratedPeakMilliseconds = 0;
        GpuUpscaleMilliseconds = GpuPresentMilliseconds = 0;
        GpuMotionMilliseconds = GpuGeneratedFrameMilliseconds = 0;
        if (_timestampReadback is null ||
            (_generatedTimestampCount == 0 && !ShouldMeasure(UpscaleTimestampSlot)) ||
            _timestampMillisecondsPerTick <= 0.0 ||
            _fence.CompletedValue < _previousCaptureFence)
        {
            return;
        }

        if (_timestampAddress == 0)
            _timestampAddress = (nint)_timestampReadback.Map<ulong>(0);
        ulong* samples = (ulong*)_timestampAddress;
        if (ShouldMeasure(UpscaleTimestampSlot))
        {
            GpuUpscaleMilliseconds = GetTimestampDelta(samples, UpscaleTimestampSlot);
            GpuPresentMilliseconds = GetTimestampDelta(samples, PresentTimestampSlot);
            GpuMotionMilliseconds = GetTimestampDelta(samples, MotionTimestampSlot);
        }
        for (int i = 0; i < _generatedTimestampCount; i++)
        {
            double elapsed = GetTimestampDelta(samples, GeneratedTimestampSlot + 2 * i);
            if (i == 0 && !_vblankPaced && !FixedFrameGeneration)
                _generatedBudget.Observe(elapsed, Stopwatch.GetTimestamp());
            if (elapsed <= 0)
                continue;
            GpuGeneratedSamples++;
            GpuGeneratedTotalMilliseconds += elapsed;
            GpuGeneratedPeakMilliseconds = Math.Max(GpuGeneratedPeakMilliseconds, elapsed);
        }
        if (GpuGeneratedSamples > 0)
            GpuGeneratedFrameMilliseconds = GpuGeneratedTotalMilliseconds / GpuGeneratedSamples;

        if (_fullCycleSubmitted && GpuUpscaleMilliseconds > 0 &&
            GpuGeneratedSamples == RequestedExtraFrames &&
            (RequestedExtraFrames == 0 || (GpuMotionMilliseconds > 0 && GpuPresentMilliseconds > 0)))
        {
            GpuFullCycleMilliseconds = GpuUpscaleMilliseconds + GpuMotionMilliseconds +
                GpuGeneratedTotalMilliseconds + GpuPresentMilliseconds;
        }
    }

    private unsafe double GetTimestampDelta(ulong* samples, int slot)
    {
        if ((_resolvedTimestampMask & (1 << slot)) == 0)
            return 0.0;
        ulong begin = samples[slot];
        ulong end = samples[slot + 1];
        return end > begin
            ? (end - begin) * _timestampMillisecondsPerTick
            : 0.0;
    }

    private ID3D12Resource CurrentUpscaledTexture =>
        (_upscaledParityOdd
            ? _upscaledPreviousTexture
            : _upscaledCurrentTexture)
        ?? throw new InvalidOperationException(
            "The upscaled working texture is unavailable.");

    private int CurrentUpscaledRenderTargetIndex =>
        _upscaledParityOdd
            ? BufferCount + 8
            : BufferCount + 4;

    private int UpscaledPairSrvIndex =>
        _upscaledParityOdd
            ? UpscaledSwappedPairSrvIndex
            : UpscaledCurrentSrvIndex;

    private int PreviousUpscaledSrvIndex =>
        _upscaledParityOdd
            ? UpscaledSwappedPreviousSrvIndex
            : UpscaledPreviousSrvIndex;

    private int LumaPairSrvIndex =>
        _lumaParityOdd
            ? LumaPyramidSwappedPairSrvIndex
            : LumaPyramidCurrentSrvIndex;

    private int CurrentLumaRenderTargetIndex =>
        _lumaParityOdd ? BufferCount + 7 : BufferCount + 6;

    private int PreviousLumaRenderTargetIndex =>
        _lumaParityOdd ? BufferCount + 6 : BufferCount + 7;


    private ID3D12PipelineState SelectUpscalePipeline(CaptureRegion region)
    {
        if (_sameAspectPipeline is not null &&
            (_stretchToFill > 0.5f ||
             (long)region.Width * _outputHeight == (long)region.Height * _outputWidth))
        {
            return _sameAspectPipeline;
        }

        return _pipelineState;
    }

    private FrameDrawResult Draw(
        ID3D12Resource currentResource,
        CaptureRegion captureRegion,
        bool frameSlotReserved = false)
    {
        bool frameSlotAvailable =
            _vblankPaced ||
            frameSlotReserved ||
            WaitForFrameSlot(
                GetSourceFrameWaitMilliseconds(),
                null);
        if (!frameSlotAvailable)
            return FrameDrawResult.NotScheduled;

        int frameIndex = checked((int)_swapChain.CurrentBackBufferIndex);
        WaitForFence(_frameFenceValues[frameIndex]);

        ID3D12CommandAllocator allocator = _commandAllocators[frameIndex];
        allocator.Reset();
        _commandList.Reset(allocator, SelectUpscalePipeline(captureRegion));

        ID3D12Resource backBuffer = _backBuffers[frameIndex];
        _commandList.ResourceBarrierTransition(
            backBuffer,
            ResourceStates.Present,
            ResourceStates.RenderTarget);
        bool sharedCaptureResource =
            ReferenceEquals(
                currentResource,
                _captureBridgeTexture);
        if (!sharedCaptureResource)
        {
            _commandList.ResourceBarrierTransition(
                currentResource,
                ResourceStates.Common,
                ResourceStates.PixelShaderResource);
        }

        CpuDescriptorHandle backBufferRenderTarget = new(
            _renderTargetStart,
            frameIndex,
            _renderTargetDescriptorSize);
        _commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _commandList.SetGraphicsRootSignature(_rootSignature);
        _commandList.SetDescriptorHeaps(_shaderResourceHeap);
        WriteTimestamp(_commandList, UpscaleTimestampSlot);
        RecordUpscalePasses(
            backBufferRenderTarget,
            captureRegion);
        WriteTimestamp(_commandList, UpscaleTimestampSlot + 1);
        ResolveTimestamps(_commandList, UpscaleTimestampSlot);

        if (!sharedCaptureResource)
        {
            _commandList.ResourceBarrierTransition(
                currentResource,
                ResourceStates.PixelShaderResource,
                ResourceStates.Common);
        }
        _commandList.ResourceBarrierTransition(
            backBuffer,
            ResourceStates.RenderTarget,
            ResourceStates.Present);
        _commandList.Close();
        _commandQueue.ExecuteCommandList(_commandList);
        if (_effectiveModel == UpscalingModel.Quality)
            _qualityHistoryValid = true;

        if (sharedCaptureResource)
            SignalBridgeRelease();

        int presentResultCode;
        try
        {
            presentResultCode = PresentFrame();
        }
        finally
        {
            ulong fenceValue = SignalFrameFence(frameIndex);
            if (sharedCaptureResource)
                _bridgeReadFenceValue = fenceValue;
        }

        if (presentResultCode != 0)
            return FrameDrawResult.Rejected;

        _lastRealPresentationTimestamp =
            Stopwatch.GetTimestamp();
        return FrameDrawResult.Presented;
    }

    private void RecordUpscalePasses(
        CpuDescriptorHandle finalRenderTarget,
        CaptureRegion captureRegion,
        CpuDescriptorHandle? secondaryRenderTarget = null)
    {
        bool qualityTemporalPass =
            _effectiveModel == UpscalingModel.Quality;
        if (qualityTemporalPass && _fuseQualityPasses)
        {
            ID3D12Resource qualityResolvedSingle =
                _qualityResolvedTexture
                ?? throw new InvalidOperationException(
                    "The quality temporal resolve surface is unavailable.");
            ID3D12Resource qualityHistorySingle =
                _qualityHistoryTexture
                ?? throw new InvalidOperationException(
                    "The quality history surface is unavailable.");

            _qualityParityOdd = !_qualityParityOdd;
            ID3D12Resource singleTarget =
                _qualityParityOdd
                    ? qualityHistorySingle
                    : qualityResolvedSingle;

            _commandList.ResourceBarrierTransition(
                singleTarget,
                ResourceStates.PixelShaderResource,
                ResourceStates.RenderTarget);
            CpuDescriptorHandle singleRenderTarget = new(
                _renderTargetStart,
                _qualityParityOdd
                    ? BufferCount + 9
                    : BufferCount + 1,
                _renderTargetDescriptorSize);
            if (secondaryRenderTarget is CpuDescriptorHandle displayTarget)
            {
                _commandList.SetPipelineState(_directPresentPipelineState);
                _commandList.OMSetRenderTargets(
                    [singleRenderTarget, finalRenderTarget, displayTarget]);
            }
            else
            {
                _commandList.OMSetRenderTargets([singleRenderTarget, finalRenderTarget]);
            }
            _commandList.RSSetViewport(
                new Viewport(0, 0, _outputWidth, _outputHeight));
            _commandList.RSSetScissorRect(
                new RectI(0, 0, _outputWidth, _outputHeight));
            UpscaleParameters singleParameters = new()
            {
                SourceWidth = captureRegion.Width,
                SourceHeight = captureRegion.Height,
                OutputWidth = _outputWidth,
                OutputHeight = _outputHeight,
                TexelSize = _captureTexel,
                Sharpness = (float)_configuration.Sharpness,
                StretchToFill = _stretchToFill,
                PhaseOrGain = _qualityGain,
                HistoryScale = _qualityHistoryValid
                    ? (float)Math.Clamp(_captureIntervalMilliseconds / 16.7, 0.5, 2.5)
                    : 0f,
                ReconstructionStrength = _reconstructionStrength
            };
            _commandList.SetGraphicsRoot32BitConstants(
                0,
                ref singleParameters);
            _commandList.SetGraphicsRootDescriptorTable(
                1,
                new GpuDescriptorHandle(
                    _shaderResourceStart,
                    _qualityParityOdd
                        ? QualitySingleSwappedPairSrvIndex
                        : QualitySingleHistoryPairSrvIndex,
                    _shaderResourceDescriptorSize));
            _commandList.DrawInstanced(3, 1, 0, 0);
            _commandList.ResourceBarrierTransition(
                singleTarget,
                ResourceStates.RenderTarget,
                ResourceStates.PixelShaderResource);
            _qualityHistoryValid = true;
            return;
        }

        UpscaleParameters parameters = new()
        {
            SourceWidth = captureRegion.Width,
            SourceHeight = captureRegion.Height,
            OutputWidth = qualityTemporalPass
                ? _qualityIntermediateWidth
                : _outputWidth,
            OutputHeight = qualityTemporalPass
                ? _qualityIntermediateHeight
                : _outputHeight,
            TexelSize = _captureTexel,
            Sharpness = (float)_configuration.Sharpness,
            StretchToFill = _stretchToFill,
            PhaseOrGain = _spatialGain,
            ReconstructionStrength = _reconstructionStrength,
            HistoryScale = 1f
        };
        if (qualityTemporalPass)
        {
            ID3D12Resource qualityIntermediate =
                _qualityIntermediateTexture
                ?? throw new InvalidOperationException(
                    "The quality reconstruction surface is unavailable.");
            ID3D12Resource qualityHistory =
                _qualityHistoryTexture
                ?? throw new InvalidOperationException(
                    "The quality history surface is unavailable.");
            ID3D12Resource qualityResolved =
                _qualityResolvedTexture
                ?? throw new InvalidOperationException(
                    "The quality temporal resolve surface is unavailable.");
            ID3D12PipelineState qualityTemporalPipeline =
                _qualityTemporalPipelineState
                ?? throw new InvalidOperationException(
                    "The quality temporal pass is unavailable.");
            ID3D12PipelineState qualityPostSpatialPipeline =
                _qualityPostSpatialPipelineState
                ?? throw new InvalidOperationException(
                    "The quality post-spatial pass is unavailable.");
            _commandList.ResourceBarrierTransition(
                qualityIntermediate,
                ResourceStates.PixelShaderResource,
                ResourceStates.RenderTarget);
            _commandList.RSSetViewport(
                new Viewport(
                    0,
                    0,
                    _qualityIntermediateWidth,
                    _qualityIntermediateHeight));
            _commandList.RSSetScissorRect(
                new RectI(
                    0,
                    0,
                    _qualityIntermediateWidth,
                    _qualityIntermediateHeight));
            CpuDescriptorHandle qualityRenderTarget = new(
                _renderTargetStart,
                BufferCount,
                _renderTargetDescriptorSize);
            _commandList.OMSetRenderTargets(qualityRenderTarget);
            _commandList.SetGraphicsRoot32BitConstants(
                0,
                ref parameters);
            _commandList.SetGraphicsRootDescriptorTable(
                1,
                new GpuDescriptorHandle(
                    _shaderResourceStart,
                    0,
                    _shaderResourceDescriptorSize));
            _commandList.DrawInstanced(3, 1, 0, 0);
            _qualityParityOdd = !_qualityParityOdd;
            ID3D12Resource qualityResolveTarget =
                _qualityParityOdd
                    ? qualityHistory
                    : qualityResolved;
            TransitionRenderTargets(qualityIntermediate, qualityResolveTarget);
            _commandList.SetPipelineState(qualityTemporalPipeline);
            CpuDescriptorHandle qualityResolvedRenderTarget = new(
                _renderTargetStart,
                _qualityParityOdd
                    ? BufferCount + 9
                    : BufferCount + 1,
                _renderTargetDescriptorSize);

            _commandList.OMSetRenderTargets(qualityResolvedRenderTarget);
            _commandList.RSSetViewport(
                new Viewport(
                    0,
                    0,
                    _qualityResolvedWidth,
                    _qualityResolvedHeight));
            _commandList.RSSetScissorRect(
                new RectI(
                    0,
                    0,
                    _qualityResolvedWidth,
                    _qualityResolvedHeight));
            UpscaleParameters temporalParameters = new()
            {
                SourceWidth = _qualityIntermediateWidth,
                SourceHeight = _qualityIntermediateHeight,
                OutputWidth = _qualityResolvedWidth,
                OutputHeight = _qualityResolvedHeight,
                Sharpness = (float)_configuration.Sharpness,
                StretchToFill = _stretchToFill,
                PhaseOrGain = _qualityGain,
                HistoryScale = _qualityHistoryValid
                    ? (float)Math.Clamp(_captureIntervalMilliseconds / 16.7, 0.5, 2.5)
                    : 0f
            };
            _commandList.SetGraphicsRoot32BitConstants(
                0,
                ref temporalParameters);
            _commandList.SetGraphicsRootDescriptorTable(
                1,
                new GpuDescriptorHandle(
                    _shaderResourceStart,
                    _qualityParityOdd
                        ? QualitySwappedResolvePairSrvIndex
                        : QualityIntermediateSrvIndex,
                    _shaderResourceDescriptorSize));
            _commandList.DrawInstanced(3, 1, 0, 0);
            _commandList.ResourceBarrierTransition(
                qualityResolveTarget,
                ResourceStates.RenderTarget,
                ResourceStates.PixelShaderResource);
            _commandList.SetPipelineState(qualityPostSpatialPipeline);
            _commandList.OMSetRenderTargets(finalRenderTarget);
            _commandList.RSSetViewport(
                new Viewport(
                    0,
                    0,
                    _outputWidth,
                    _outputHeight));
            _commandList.RSSetScissorRect(
                new RectI(
                    0,
                    0,
                    _outputWidth,
                    _outputHeight));
            UpscaleParameters postSpatialParameters = new()
            {
                SourceWidth = _qualityResolvedWidth,
                SourceHeight = _qualityResolvedHeight,
                OutputWidth = _outputWidth,
                OutputHeight = _outputHeight,
                TexelSize = _resolvedTexel,
                Sharpness = (float)_configuration.Sharpness,
                StretchToFill = _stretchToFill,
                PhaseOrGain = _postSpatialGain,
                HistoryScale = 1f
            };
            _commandList.SetGraphicsRoot32BitConstants(
                0,
                ref postSpatialParameters);
            _commandList.SetGraphicsRootDescriptorTable(
                1,
                new GpuDescriptorHandle(
                    _shaderResourceStart,
                    _qualityParityOdd
                        ? QualitySwappedPostPairSrvIndex
                        : QualityResolvedSrvIndex,
                    _shaderResourceDescriptorSize));
            _commandList.DrawInstanced(3, 1, 0, 0);
        }
        else
        {
            _commandList.RSSetViewport(
                new Viewport(
                    0,
                    0,
                    _outputWidth,
                    _outputHeight));
            _commandList.RSSetScissorRect(
                new RectI(
                    0,
                    0,
                    _outputWidth,
                    _outputHeight));
            if (secondaryRenderTarget is CpuDescriptorHandle displayTarget)
            {
                _commandList.SetPipelineState(
                    _directPresentPipelineState);
                _commandList.OMSetRenderTargets(
                    [finalRenderTarget, displayTarget]);
            }
            else
            {
                _commandList.OMSetRenderTargets(finalRenderTarget);
            }
            _commandList.SetGraphicsRoot32BitConstants(
                0,
                ref parameters);
            _commandList.SetGraphicsRootDescriptorTable(
                1,
                new GpuDescriptorHandle(
                    _shaderResourceStart,
                    0,
                    _shaderResourceDescriptorSize));
            _commandList.DrawInstanced(3, 1, 0, 0);
        }
    }

    private void DrawUpscaleToTexture(
        ID3D12Resource currentResource,
        CaptureRegion captureRegion)
    {

        _upscaledParityOdd = !_upscaledParityOdd;
        ID3D12Resource upscaledCurrent = CurrentUpscaledTexture;

        int backBufferIndex = -1;
        CpuDescriptorHandle? displayRenderTarget = null;
        if (_upscaleWroteBackBuffer)
        {
            backBufferIndex =
                checked((int)_swapChain.CurrentBackBufferIndex);
            displayRenderTarget = new CpuDescriptorHandle(
                _renderTargetStart,
                backBufferIndex,
                _renderTargetDescriptorSize);
            WaitForFence(_frameFenceValues[backBufferIndex]);
        }

        WaitForFence(_upscaleFenceValue);
        _upscaleCommandAllocator!.Reset();
        _commandList.Reset(_upscaleCommandAllocator, SelectUpscalePipeline(captureRegion));
        if (backBufferIndex >= 0)
        {
            _commandList.ResourceBarrierTransition(
                _backBuffers[backBufferIndex],
                ResourceStates.Present,
                ResourceStates.RenderTarget);
        }

        ResourceStates upscaledCurrentState =
            ResourceStates.PixelShaderResource;
        bool sharedCaptureResource =
            ReferenceEquals(
                currentResource,
                _captureBridgeTexture);
        if (!sharedCaptureResource)
        {
            _commandList.ResourceBarrierTransition(
                currentResource,
                ResourceStates.Common,
                ResourceStates.PixelShaderResource);
        }

        _commandList.ResourceBarrierTransition(
            upscaledCurrent,
            upscaledCurrentState,
            ResourceStates.RenderTarget);
        _commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _commandList.SetGraphicsRootSignature(_rootSignature);
        _commandList.SetDescriptorHeaps(_shaderResourceHeap);
        CpuDescriptorHandle upscaledRenderTarget = new(
            _renderTargetStart,
            CurrentUpscaledRenderTargetIndex,
            _renderTargetDescriptorSize);
        WriteTimestamp(_commandList, UpscaleTimestampSlot);
        RecordUpscalePasses(
            upscaledRenderTarget,
            captureRegion,
            displayRenderTarget);
        _commandList.ResourceBarrierTransition(
            upscaledCurrent,
            ResourceStates.RenderTarget,
            ResourceStates.PixelShaderResource);
        if (backBufferIndex >= 0)
        {
            _commandList.ResourceBarrierTransition(
                _backBuffers[backBufferIndex],
                ResourceStates.RenderTarget,
                ResourceStates.Present);
        }
        WriteTimestamp(_commandList, UpscaleTimestampSlot + 1);
        if (backBufferIndex >= 0)
            ResolveTimestamps(_commandList, UpscaleTimestampSlot);
        if (!sharedCaptureResource)
        {
            _commandList.ResourceBarrierTransition(
                currentResource,
                ResourceStates.PixelShaderResource,
                ResourceStates.Common);
        }
        _commandList.Close();
        _commandQueue.ExecuteCommandList(_commandList);
        if (_effectiveModel == UpscalingModel.Quality)
            _qualityHistoryValid = true;

        ulong fenceValue = _nextFenceValue++;
        _commandQueue.Signal(_fence, fenceValue);
        _upscaleFenceValue = fenceValue;
        if (backBufferIndex >= 0)
            _frameFenceValues[backBufferIndex] = fenceValue;
        _lastSubmittedFenceValue = fenceValue;
        if (sharedCaptureResource)
        {
            _bridgeReadFenceValue = fenceValue;
            SignalBridgeRelease();
        }
    }

    private bool ShouldSkipGeneratedFrame(long targetTimestamp, double intervalMilliseconds) =>
        _shouldInterrupt?.Invoke() == true ||
        (!FixedFrameGeneration &&
         -MillisecondsUntil(targetTimestamp) > GetLateToleranceMilliseconds(intervalMilliseconds));

    private FrameDrawResult DrawGeneratedFrame(
        float interpolationPhase,
        ref bool frameSlotReserved,
        long targetTimestamp,
        double intervalMilliseconds,
        int groupIndex = -1)
    {
        bool frameSlotAvailable =
            FixedFrameGeneration ||
            frameSlotReserved ||
            WaitForFrameSlot(
                GetGeneratedFrameWaitMilliseconds(targetTimestamp, intervalMilliseconds),
                _shouldInterrupt);
        if (!frameSlotAvailable)
            return FrameDrawResult.NoSlot;

        frameSlotReserved = true;
        int frameIndex = checked((int)_swapChain.CurrentBackBufferIndex);
        if (groupIndex < 0)
            WaitForFence(_frameFenceValues[frameIndex]);
        if (ShouldSkipGeneratedFrame(targetTimestamp, intervalMilliseconds))
            return FrameDrawResult.NotScheduled;

        AttemptedGeneratedFrames++;

        int allocatorIndex = groupIndex >= 0 ? groupIndex : frameIndex;
        ID3D12CommandAllocator allocator = _commandAllocators[allocatorIndex];
        if (groupIndex < 0)
            allocator.Reset();
        _commandList.Reset(allocator, _motionPending
            ? _lumaDownsamplePipelineState : _frameGenerationPipelineState);
        _commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        _commandList.SetGraphicsRootSignature(_rootSignature);
        _commandList.SetDescriptorHeaps(_shaderResourceHeap);
        var blend = new System.Numerics.Vector3(_outputTexel, interpolationPhase);
        _commandList.SetGraphicsRoot32BitConstants(0, blend, 0);
        if (_motionPending)
        {
            RecordMotionEstimation();
            _motionPending = false;
            _commandList.SetPipelineState(_frameGenerationPipelineState);
        }
        int blendSlot = GeneratedTimestampSlot + _generatedTimestampCount * 2;
        bool measureGenerated = _timestampHeap is not null && blendSlot < TimestampSlotCount && ShouldMeasure(blendSlot);
        if (measureGenerated)
            WriteTimestamp(_commandList, blendSlot);

        ID3D12Resource backBuffer = _backBuffers[frameIndex];
        _commandList.ResourceBarrierTransition(
            backBuffer,
            ResourceStates.Present,
            ResourceStates.RenderTarget);
        _commandList.RSSetViewport(
            new Viewport(
                0,
                0,
                _outputWidth,
                _outputHeight));
        _commandList.RSSetScissorRect(
            new RectI(
                0,
                0,
                _outputWidth,
                _outputHeight));
        CpuDescriptorHandle backBufferRenderTarget = new(
            _renderTargetStart,
            frameIndex,
            _renderTargetDescriptorSize);
        _commandList.OMSetRenderTargets(backBufferRenderTarget);
        _commandList.SetGraphicsRootDescriptorTable(
            1,
            new GpuDescriptorHandle(
                _shaderResourceStart,
                UpscaledPairSrvIndex,
                _shaderResourceDescriptorSize));
        _commandList.SetGraphicsRootDescriptorTable(
            2,
            new GpuDescriptorHandle(
                _shaderResourceStart,
                MotionVectorFilteredSrvIndex,
                _shaderResourceDescriptorSize));
        _commandList.DrawInstanced(3, 1, 0, 0);
        _commandList.ResourceBarrierTransition(
            backBuffer,
            ResourceStates.RenderTarget,
            ResourceStates.Present);
        if (measureGenerated)
        {
            WriteTimestamp(_commandList, blendSlot + 1);
            _generatedTimestampCount++;
        }
        _commandList.Close();
        _commandQueue.ExecuteCommandList(_commandList);

        if (groupIndex < 0 || AttemptedGeneratedFrames == RequestedExtraFrames)
            SignalFrameFence(allocatorIndex);

        WaitForPresentation(targetTimestamp);

        if (ShouldSkipGeneratedFrame(targetTimestamp, intervalMilliseconds))
            return FrameDrawResult.NotScheduled;

        frameSlotReserved = false;
        int presentResultCode = PresentFrame();
        return presentResultCode != 0
            ? FrameDrawResult.Rejected
            : FrameDrawResult.Presented;
    }

    private ulong SignalFrameFence(int index)
    {
        ulong fenceValue = _nextFenceValue++;
        _commandQueue.Signal(_fence, fenceValue);
        _lastSubmittedFenceValue = fenceValue;
        _frameFenceValues[index] = fenceValue;
        return fenceValue;
    }

    private FrameDrawResult PresentUpscaledFrame(
        bool frameSlotReserved,
        long targetTimestamp = 0)
    {
        ID3D12Resource upscaledCurrent = CurrentUpscaledTexture;

        bool frameSlotAvailable =
            FixedFrameGeneration ||
            frameSlotReserved ||
            WaitForFrameSlot(
                GetSourceFrameWaitMilliseconds(),
                null);
        if (!frameSlotAvailable)
            return FrameDrawResult.NotScheduled;

        int frameIndex = checked((int)_swapChain.CurrentBackBufferIndex);
        if (_upscaleWroteBackBuffer)
        {
            WaitForPresentation(targetTimestamp);
            int directResultCode = PresentFrame();

            if (directResultCode != 0)
                return FrameDrawResult.Rejected;

            _lastRealPresentationTimestamp =
                Stopwatch.GetTimestamp();
            return FrameDrawResult.Presented;
        }

        WaitForFence(_frameFenceValues[frameIndex]);

        ID3D12CommandAllocator allocator = _commandAllocators[frameIndex];
        allocator.Reset();
        _commandList.Reset(allocator, _presentPipelineState);
        WriteTimestamp(_commandList, PresentTimestampSlot);
        ID3D12Resource backBuffer = _backBuffers[frameIndex];
        if (_presentPipelineState is not null)
        {
            _commandList.ResourceBarrierTransition(
                backBuffer, ResourceStates.Present, ResourceStates.RenderTarget);
            _commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _commandList.SetGraphicsRootSignature(_rootSignature);
            _commandList.SetDescriptorHeaps(_shaderResourceHeap);
            _commandList.RSSetViewport(new Viewport(0, 0, _outputWidth, _outputHeight));
            _commandList.RSSetScissorRect(new RectI(0, 0, _outputWidth, _outputHeight));
            _commandList.OMSetRenderTargets(new CpuDescriptorHandle(
                _renderTargetStart,
                frameIndex, _renderTargetDescriptorSize));
            _commandList.SetGraphicsRootDescriptorTable(1, new GpuDescriptorHandle(
                _shaderResourceStart,
                UpscaledPairSrvIndex, _shaderResourceDescriptorSize));
            _commandList.DrawInstanced(3, 1, 0, 0);
            _commandList.ResourceBarrierTransition(
                backBuffer, ResourceStates.RenderTarget, ResourceStates.Present);
        }
        else
        {
            _commandList.ResourceBarrierTransition(
                upscaledCurrent,
                ResourceStates.PixelShaderResource,
                ResourceStates.CopySource);
            _commandList.ResourceBarrierTransition(
                backBuffer,
                ResourceStates.Present,
                ResourceStates.CopyDest);
            _commandList.CopyResource(backBuffer, upscaledCurrent);
            _commandList.ResourceBarrierTransition(
                backBuffer,
                ResourceStates.CopyDest,
                ResourceStates.Present);
            _commandList.ResourceBarrierTransition(
                upscaledCurrent,
                ResourceStates.CopySource,
                ResourceStates.PixelShaderResource);
        }
        WriteTimestamp(_commandList, PresentTimestampSlot + 1);
        if (ShouldMeasure(PresentTimestampSlot))
        {
            int pairs = _generatedTimestampCount > 0 ? _generatedTimestampCount + 3 : 2;
            ResolveTimestamps(_commandList, UpscaleTimestampSlot, pairs);
        }
        else if (_generatedTimestampCount > 0)
        {
            ResolveTimestamps(_commandList, GeneratedTimestampSlot, _generatedTimestampCount);
        }
        _commandList.Close();
        _commandQueue.ExecuteCommandList(_commandList);

        WaitForPresentation(targetTimestamp);

        int presentResultCode;
        try
        {
            presentResultCode = PresentFrame();
        }
        finally
        {
            SignalFrameFence(frameIndex);
        }

        if (presentResultCode != 0)
            return FrameDrawResult.Rejected;

        _lastRealPresentationTimestamp =
            Stopwatch.GetTimestamp();
        return FrameDrawResult.Presented;
    }

    private static uint GetGeneratedFrameWaitMilliseconds(long targetTimestamp, double intervalMilliseconds)
    {
        double remaining = MillisecondsUntil(targetTimestamp) + intervalMilliseconds * 0.5;
        return (uint)Math.Clamp(Math.Ceiling(remaining), 0, MaximumGeneratedFrameWaitMilliseconds);
    }

    private uint GetSourceFrameWaitMilliseconds() =>
        (uint)Math.Clamp(
            Math.Ceiling(_outputIntervalMilliseconds * 1.15),
            2,
            MaximumGeneratedFrameWaitMilliseconds);

    private bool WaitForFrameSlot(uint waitMilliseconds, Func<bool>? cancellationRequested)
    {
        if (_frameLatencyWaitableObject == nint.Zero)
            return cancellationRequested?.Invoke() != true;

        if (WaitForFrameSignal(_recoveringFrameSlots ? 0 : waitMilliseconds, cancellationRequested))
        {
            _recoveringFrameSlots = false;
            return true;
        }

        if (cancellationRequested?.Invoke() == true || waitMilliseconds == 0 ||
            (!_recoveringFrameSlots && _fence.CompletedValue < _previousCaptureFence))
            return false;

        _recoveringFrameSlots = true;
        return true;
    }

    private unsafe bool WaitForFrameSignal(
        uint waitMilliseconds,
        Func<bool>? cancellationRequested)
    {
        if (waitMilliseconds == 0 ||
            cancellationRequested is null)
        {
            return NativeMethods.WaitForSingleObject(
                       _frameLatencyWaitableObject,
                       waitMilliseconds) == WaitObject0;
        }

        if (cancellationRequested())
            return false;
        if (_captureWakeEvent is null)
            return NativeMethods.WaitForSingleObject(_frameLatencyWaitableObject, waitMilliseconds) == WaitObject0;

        nint* handles = stackalloc nint[2]
        {
            _captureWakeEvent.SafeWaitHandle.DangerousGetHandle(), _frameLatencyWaitableObject
        };
        long start = Stopwatch.GetTimestamp();
        uint remaining = waitMilliseconds;
        while (true)
        {
            uint result = NativeMethods.WaitForMultipleObjects(2, handles, false, remaining);
            if (result == WaitObject0 + 1)
                return true;
            if (result != WaitObject0 || cancellationRequested())
                return false;

            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (elapsed >= waitMilliseconds)
                return false;
            remaining = (uint)Math.Ceiling(waitMilliseconds - elapsed);
        }
    }

    private int PresentFrame()
    {
        PresentFlags presentFlags = _vblankPaced || FixedFrameGeneration
            ? PresentFlags.None : PresentFlags.DoNotWait;
        if (!_vblankPaced && _tearingSupported)
            presentFlags |= PresentFlags.AllowTearing;

        long retryStart = 0;
        while (true)
        {
            if (FixedFrameGeneration && _shouldInterrupt?.Invoke() == true)
                return DxgiErrorWasStillDrawing;

            var result = _swapChain.Present(_vblankPaced ? 1u : 0u, presentFlags);
            if (result.Code == 0)
                return 0;

            if (result.Code != DxgiErrorWasStillDrawing)
                result.CheckError();
            else if (FixedFrameGeneration)
            {
                if (retryStart == 0)
                    retryStart = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(retryStart).TotalMilliseconds < GpuFenceWaitTimeoutMilliseconds)
                {
                    if (_frameLatencyWaitableObject == nint.Zero)
                        Thread.Sleep(1);
                    else
                        WaitForFrameSignal(GetSourceFrameWaitMilliseconds(), _shouldInterrupt);
                    continue;
                }
            }

            _recoveringFrameSlots = false;
            RejectedPresents++;
            return result.Code;
        }
    }

    private enum FrameDrawResult
    {
        NotScheduled,
        NoSlot,
        Presented,
        Rejected
    }

    private void EnsureCaptureBridge(int width, int height, Format format)
    {
        bool resourcesAvailable = _usesNvidiaReadbackInterop
            ? _nvidiaReadbackTexture is not null &&
              _nvidiaInputTexture is not null &&
              _nvidiaUploadBuffer is not null
            : _captureBridgeTexture is not null &&
              _captureBridgeTexture11 is not null;
        if (resourcesAvailable &&
            _captureBridgeWidth == width &&
            _captureBridgeHeight == height &&
            _captureBridgeFormat == format)
        {
            return;
        }

        if (resourcesAvailable)
        {
            WaitForAllFrames();
            _captureContext.Flush();
        }
        _captureBridgeTexture11?.Dispose();
        _captureBridgeTexture?.Dispose();
        _nvidiaReadbackTexture?.Dispose();
        _nvidiaInputTexture?.Dispose();
        ReleaseNvidiaUpload();
        _captureBridgeTexture11 = null;
        _captureBridgeTexture = null;
        _nvidiaReadbackTexture = null;
        _nvidiaInputTexture = null;


        if (_usesNvidiaReadbackInterop)
        {
            _nvidiaReadbackTexture =
                _captureDevice.CreateTexture2D(
                    new Texture2DDescription(
                        format,
                        (uint)width,
                        (uint)height,
                        1,
                        1,
                        BindFlags.None,
                        ResourceUsage.Staging,
                        CpuAccessFlags.Read));
            _nvidiaInputTexture =
                _device.CreateCommittedResource(
                    HeapType.Default,
                    ResourceDescription.Texture2D(
                        format,
                        (uint)width,
                        (uint)height),
                    ResourceStates.Common);
            _nvidiaUploadRowPitch = checked(
                (uint)((width * 4 + 255) & ~255));
            ulong uploadSize = checked(
                (ulong)_nvidiaUploadRowPitch *
                (uint)height);
            _nvidiaUploadBuffer =
                _device.CreateCommittedResource(
                    HeapType.Upload,
                    ResourceDescription.Buffer(
                        uploadSize),
                    ResourceStates.GenericRead);
        }
        else
        {
            (_captureBridgeTexture, _captureBridgeTexture11) = CreateSharedBridge(width, height, format);
        }
        _captureTexel = new(1f / width, 1f / height);
        _captureBridgeWidth = width;
        _captureBridgeHeight = height;
        _captureBridgeFormat = format;
        CreateShaderResourceViews(format);
    }

    private void TransitionRenderTargets(ID3D12Resource completed, ID3D12Resource next)
    {
        Span<ResourceBarrier> barriers = stackalloc ResourceBarrier[2];
        barriers[0] = ResourceBarrier.BarrierTransition(
            completed, ResourceStates.RenderTarget, ResourceStates.PixelShaderResource);
        barriers[1] = ResourceBarrier.BarrierTransition(
            next, ResourceStates.PixelShaderResource, ResourceStates.RenderTarget);
        _commandList.ResourceBarrier(barriers);
    }

    private void RecordMotionEstimation()
    {
        ID3D12Resource motionVectors =
            _motionVectorTexture
            ?? throw new InvalidOperationException(
                "The motion-vector texture is unavailable.");
        ID3D12Resource motionVectorsFiltered =
            _motionVectorFilteredTexture
            ?? throw new InvalidOperationException(
                "The filtered motion-vector texture is unavailable.");

        ID3D12Resource lumaCurrent =
            _lumaPyramidCurrentTexture
            ?? throw new InvalidOperationException(
                "The luma pyramid texture is unavailable.");
        ID3D12Resource lumaPrevious =
            _lumaPyramidPreviousTexture
            ?? throw new InvalidOperationException(
                "The previous luma pyramid texture is unavailable.");

        WriteTimestamp(_commandList, MotionTimestampSlot);
        _commandList.RSSetViewport(
            new Viewport(
                0,
                0,
                _motionVectorWidth,
                _motionVectorHeight));
        _commandList.RSSetScissorRect(
            new RectI(
                0,
                0,
                _motionVectorWidth,
                _motionVectorHeight));

        bool rebuildLumaHistory = !_lumaHistoryValid;
        _lumaParityOdd = !_lumaParityOdd;
        ID3D12Resource lumaTarget =
            _lumaParityOdd ? lumaPrevious : lumaCurrent;
        _commandList.ResourceBarrierTransition(
            lumaTarget,
            ResourceStates.PixelShaderResource,
            ResourceStates.RenderTarget);
        CpuDescriptorHandle lumaCurrentRenderTarget = new(
            _renderTargetStart,
            CurrentLumaRenderTargetIndex,
            _renderTargetDescriptorSize);
        _commandList.OMSetRenderTargets(lumaCurrentRenderTarget);
        _commandList.SetGraphicsRootDescriptorTable(
            1,
            new GpuDescriptorHandle(
                _shaderResourceStart,
                UpscaledPairSrvIndex,
                _shaderResourceDescriptorSize));
        _commandList.DrawInstanced(3, 1, 0, 0);

        if (rebuildLumaHistory)
        {
            ID3D12Resource lumaHistoryTarget =
                _lumaParityOdd ? lumaCurrent : lumaPrevious;
            TransitionRenderTargets(lumaTarget, lumaHistoryTarget);
            CpuDescriptorHandle lumaPreviousRenderTarget = new(
                _renderTargetStart,
                PreviousLumaRenderTargetIndex,
                _renderTargetDescriptorSize);
            _commandList.OMSetRenderTargets(
                lumaPreviousRenderTarget);
            _commandList.SetGraphicsRootDescriptorTable(
                1,
                new GpuDescriptorHandle(
                    _shaderResourceStart,
                    PreviousUpscaledSrvIndex,
                    _shaderResourceDescriptorSize));
            _commandList.DrawInstanced(3, 1, 0, 0);
            lumaTarget = lumaHistoryTarget;
        }

        _lumaHistoryValid = true;

        ID3D12Resource motionCoarse =
            _motionCoarseTexture
            ?? throw new InvalidOperationException(
                "The coarse motion texture is unavailable.");
        _commandList.SetPipelineState(
            _motionCoarsePipelineState);
        TransitionRenderTargets(lumaTarget, motionCoarse);
        _commandList.RSSetViewport(
            new Viewport(0, 0, _motionCoarseWidth, _motionCoarseHeight));
        _commandList.RSSetScissorRect(
            new RectI(0, 0, _motionCoarseWidth, _motionCoarseHeight));
        CpuDescriptorHandle motionCoarseRenderTarget = new(
            _renderTargetStart,
            BufferCount + 10,
            _renderTargetDescriptorSize);
        _commandList.OMSetRenderTargets(motionCoarseRenderTarget);
        var coarse = new System.Numerics.Vector3(rebuildLumaHistory ? 0f : 1f, _motionCoarseWidth, _motionCoarseHeight);
        _commandList.SetGraphicsRoot32BitConstants(0, coarse, HistoryScaleOffset);
        _commandList.SetGraphicsRootDescriptorTable(
            1,
            new GpuDescriptorHandle(
                _shaderResourceStart,
                LumaPairSrvIndex,
                _shaderResourceDescriptorSize));
        _commandList.SetGraphicsRootDescriptorTable(
            2,
            new GpuDescriptorHandle(
                _shaderResourceStart,
                MotionVectorFilteredSrvIndex,
                _shaderResourceDescriptorSize));
        _commandList.DrawInstanced(3, 1, 0, 0);
        _commandList.RSSetViewport(
            new Viewport(0, 0, _motionVectorWidth, _motionVectorHeight));
        _commandList.RSSetScissorRect(
            new RectI(0, 0, _motionVectorWidth, _motionVectorHeight));
        var grid = new System.Numerics.Vector2(_motionVectorWidth, _motionVectorHeight);
        _commandList.SetGraphicsRoot32BitConstants(0, grid, OutputSizeOffset);
        _commandList.SetPipelineState(
            _motionEstimatePipelineState);
        TransitionRenderTargets(motionCoarse, motionVectors);
        CpuDescriptorHandle motionRenderTarget = new(
            _renderTargetStart,
            BufferCount + 2,
            _renderTargetDescriptorSize);
        _commandList.OMSetRenderTargets(motionRenderTarget);
        _commandList.SetGraphicsRootDescriptorTable(
            2,
            new GpuDescriptorHandle(
                _shaderResourceStart,
                MotionCoarseSrvIndex,
                _shaderResourceDescriptorSize));
        _commandList.DrawInstanced(3, 1, 0, 0);
        TransitionRenderTargets(motionVectors, motionVectorsFiltered);
        _commandList.SetPipelineState(
            _motionFilterPipelineState);
        CpuDescriptorHandle motionFilteredRenderTarget = new(
            _renderTargetStart,
            BufferCount + 3,
            _renderTargetDescriptorSize);
        _commandList.OMSetRenderTargets(
            motionFilteredRenderTarget);
        _commandList.SetGraphicsRootDescriptorTable(
            2,
            new GpuDescriptorHandle(
                _shaderResourceStart,
                MotionVectorSrvIndex,
                _shaderResourceDescriptorSize));
        _commandList.DrawInstanced(3, 1, 0, 0);
        _commandList.ResourceBarrierTransition(
            motionVectorsFiltered,
            ResourceStates.RenderTarget,
            ResourceStates.PixelShaderResource);
        WriteTimestamp(_commandList, MotionTimestampSlot + 1);
    }

    private unsafe ID3D12Resource CopyCaptureBridgeToNvidiaInput()
    {
        ID3D11Texture2D readback =
            _nvidiaReadbackTexture
            ?? throw new InvalidOperationException(
                "The NVIDIA readback texture is unavailable.");
        ID3D12Resource input =
            _nvidiaInputTexture
            ?? throw new InvalidOperationException(
                "The NVIDIA render input texture is unavailable.");
        ID3D12Resource upload =
            _nvidiaUploadBuffer
            ?? throw new InvalidOperationException(
                "The NVIDIA upload buffer is unavailable.");

        WaitForFence(_historyFenceValue);
        if (_nvidiaUploadAddress == 0)
            _nvidiaUploadAddress = (nint)upload.Map<byte>(0);
        byte* uploadPointer = (byte*)_nvidiaUploadAddress;
        _captureContext.Map(
            readback,
            0,
            MapMode.Read,
            Vortice.Direct3D11.MapFlags.None,
            out MappedSubresource mapped).CheckError();

        try
        {
            uint rowBytes = checked(
                (uint)_captureBridgeWidth * 4);
            if (mapped.RowPitch == rowBytes && _nvidiaUploadRowPitch == rowBytes)
            {
                long size = (long)rowBytes * _captureBridgeHeight;
                Buffer.MemoryCopy((void*)mapped.DataPointer, uploadPointer, size, size);
            }
            else
            {
                for (int row = 0; row < _captureBridgeHeight; row++)
                {
                    void* source = (byte*)mapped.DataPointer +
                        row * mapped.RowPitch;
                    void* destination = uploadPointer +
                        row * _nvidiaUploadRowPitch;
                    Buffer.MemoryCopy(
                        source,
                        destination,
                        _nvidiaUploadRowPitch,
                        rowBytes);
                }
            }
        }
        finally
        {

            _captureContext.Unmap(readback, 0);
        }

        _historyCommandAllocator!.Reset();
        _historyCommandList!.Reset(
            _historyCommandAllocator,
            null);
        _historyCommandList.ResourceBarrierTransition(
            input,
            ResourceStates.Common,
            ResourceStates.CopyDest);
        PlacedSubresourceFootPrint footprint = new()
        {
            Offset = 0,
            Footprint = new SubresourceFootPrint(
                _captureBridgeFormat,
                (uint)_captureBridgeWidth,
                (uint)_captureBridgeHeight,
                1,
                _nvidiaUploadRowPitch)
        };
        _historyCommandList.CopyTextureRegion(
            new TextureCopyLocation(input, 0),
            0,
            0,
            0,
            new TextureCopyLocation(upload, footprint));
        _historyCommandList.ResourceBarrierTransition(
            input,
            ResourceStates.CopyDest,
            ResourceStates.Common);
        _historyCommandList.Close();
        _commandQueue.ExecuteCommandList(
            _historyCommandList);

        ulong copyFenceValue = _nextFenceValue++;
        _commandQueue.Signal(
            _fence,
            copyFenceValue);
        _historyFenceValue = copyFenceValue;
        _lastSubmittedFenceValue = copyFenceValue;
        return input;
    }

    private void QueueCaptureCopy(ID3D11Texture2D sourceTexture, CaptureRegion region, int width, int height)
    {
        ID3D11Texture2D captureTarget =
            _usesNvidiaReadbackInterop
                ? _nvidiaReadbackTexture
                    ?? throw new InvalidOperationException(
                        "The NVIDIA readback texture is unavailable.")
                : _captureBridgeTexture11
                    ?? throw new InvalidOperationException(
                        "The shared Direct3D capture texture is unavailable.");

        if (!_usesNvidiaReadbackInterop)
        {
            if (_usesCpuSynchronisedCaptureInterop)
            {
                if (_bridgeReadFenceValue != 0)
                    WaitForFence(_bridgeReadFenceValue);
            }
            else if (_bridgeReleaseInteropValue != 0 &&
                     _interopFence!.CompletedValue < _bridgeReleaseInteropValue)
            {
                _captureContext4!.Wait(
                    _captureFence!,
                    _bridgeReleaseInteropValue);
            }
        }

        if (region.Width == width && region.Height == height)
        {
            _captureContext.CopyResource(captureTarget, sourceTexture);
        }
        else
        {
            Vortice.Mathematics.Box bounds = new(
                region.Left, region.Top, 0,
                region.Left + region.Width, region.Top + region.Height, 1);
            _captureContext.CopySubresourceRegion(
                captureTarget, 0, 0, 0, 0, sourceTexture, 0, bounds);
        }
        if (_usesCpuSynchronisedCaptureInterop)
        {
            ID3D11Query completionQuery =
                _captureCompletionQuery
                ?? throw new InvalidOperationException(
                    "The capture completion query is unavailable.");
            _captureContext.End(completionQuery);
            _captureContext.Flush();
            long copyStart = Stopwatch.GetTimestamp();
            while (!_captureContext.IsDataAvailable(completionQuery, AsyncGetDataFlags.DoNotFlush))
            {
                if (Stopwatch.GetElapsedTime(copyStart).TotalMilliseconds >=
                    GpuFenceWaitTimeoutMilliseconds)
                {
                    throw new TimeoutException(
                        "The capture copy did not finish within 500 milliseconds.");
                }

                Thread.Yield();
            }
        }
        else
        {
            ulong copyReadyValue = ++_interopFenceValue;
            _captureContext4!.Signal(_captureFence!, copyReadyValue);
            _captureContext.Flush();
            if (_interopFence!.CompletedValue < copyReadyValue)
                _commandQueue.Wait(_interopFence, copyReadyValue);
        }
    }

    private void SignalBridgeRelease()
    {
        if (_interopFence is null)
            return;

        ulong value = ++_interopFenceValue;
        _commandQueue.Signal(_interopFence, value);
        _bridgeReleaseInteropValue = value;
    }


    private void CreateSwappedLumaViews(
        CpuDescriptorHandle start,
        Vortice.Direct3D12.ShaderResourceViewDescription lumaDescription)
    {
        _device.CreateShaderResourceView(
            _lumaPyramidPreviousTexture,
            lumaDescription,
            new CpuDescriptorHandle(
                start,
                LumaPyramidSwappedPairSrvIndex,
                _shaderResourceDescriptorSize));
        _device.CreateShaderResourceView(
            _lumaPyramidCurrentTexture,
            lumaDescription,
            new CpuDescriptorHandle(
                start,
                LumaPyramidSwappedPairSrvIndex + 1,
                _shaderResourceDescriptorSize));

    }

    private void CreateShaderResourceViews(Format format)
    {
        Vortice.Direct3D12.ShaderResourceViewDescription description = new()
        {
            Shader4ComponentMapping = ShaderComponentMapping.Default,
            Format = format,
            ViewDimension = Vortice.Direct3D12.ShaderResourceViewDimension.Texture2D,
            Texture2D = new Vortice.Direct3D12.Texture2DShaderResourceView
            {
                MipLevels = 1
            }
        };

        CpuDescriptorHandle start =
            _shaderResourceHeap.GetCPUDescriptorHandleForHeapStart();
        _device.CreateShaderResourceView(
            _usesNvidiaReadbackInterop
                ? _nvidiaInputTexture
                : _captureBridgeTexture,
            description,
            start);

        CpuDescriptorHandle historyHandle = new(
            start,
            1,
            _shaderResourceDescriptorSize);
        _device.CreateShaderResourceView(
            _usesNvidiaReadbackInterop
                ? _nvidiaInputTexture
                : _captureBridgeTexture,
            description,
            historyHandle);

        if (_frameGenerationConfigured)
        {
            Vortice.Direct3D12.ShaderResourceViewDescription motionDescription =
                description;
            motionDescription.Format = MotionSearchFormat;
            CpuDescriptorHandle motionHandle = new(
                start,
                MotionVectorSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _motionVectorTexture,
                motionDescription,
                motionHandle);
            CpuDescriptorHandle motionCoarseHandle = new(
                start,
                MotionCoarseSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _motionCoarseTexture,
                motionDescription,
                motionCoarseHandle);
            motionDescription.Format = MotionVectorFormat;
            CpuDescriptorHandle motionFilteredHandle = new(
                start,
                MotionVectorFilteredSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _motionVectorFilteredTexture,
                motionDescription,
                motionFilteredHandle);

            Vortice.Direct3D12.ShaderResourceViewDescription outputDescription =
                description;
            outputDescription.Format = Format.B8G8R8A8_UNorm;
            CpuDescriptorHandle upscaledCurrentHandle = new(
                start,
                UpscaledCurrentSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _upscaledCurrentTexture,
                outputDescription,
                upscaledCurrentHandle);
            CpuDescriptorHandle upscaledPreviousHandle = new(
                start,
                UpscaledPreviousSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _upscaledPreviousTexture,
                outputDescription,
                upscaledPreviousHandle);
            CpuDescriptorHandle swappedPairHandle = new(
                start,
                UpscaledSwappedPairSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _upscaledPreviousTexture,
                outputDescription,
                swappedPairHandle);
            CpuDescriptorHandle swappedPreviousHandle = new(
                start,
                UpscaledSwappedPreviousSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _upscaledCurrentTexture,
                outputDescription,
                swappedPreviousHandle);
            Vortice.Direct3D12.ShaderResourceViewDescription lumaDescription =
                description;
            lumaDescription.Format = LumaPyramidFormat;
            CpuDescriptorHandle lumaCurrentHandle = new(
                start,
                LumaPyramidCurrentSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _lumaPyramidCurrentTexture,
                lumaDescription,
                lumaCurrentHandle);
            CpuDescriptorHandle lumaPreviousHandle = new(
                start,
                LumaPyramidPreviousSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _lumaPyramidPreviousTexture,
                lumaDescription,
                lumaPreviousHandle);

            CreateSwappedLumaViews(start, lumaDescription);
        }

        if (_effectiveModel == UpscalingModel.Quality)
        {
            Vortice.Direct3D12.ShaderResourceViewDescription
                qualityDescription = description;
            qualityDescription.Format =
                QualityIntermediateFormat;
            if (!_fuseQualityPasses)
            {
                CpuDescriptorHandle qualityHandle = new(
                    start,
                    QualityIntermediateSrvIndex,
                    _shaderResourceDescriptorSize);
                _device.CreateShaderResourceView(
                    _qualityIntermediateTexture,
                    qualityDescription,
                    qualityHandle);
                CpuDescriptorHandle qualityPairHandle = new(
                    start,
                    QualityIntermediateSrvIndex + 1,
                    _shaderResourceDescriptorSize);
                _device.CreateShaderResourceView(
                    _qualityHistoryTexture,
                    qualityDescription,
                    qualityPairHandle);

                CpuDescriptorHandle qualityResolvedHandle = new(
                    start,
                    QualityResolvedSrvIndex,
                    _shaderResourceDescriptorSize);
                _device.CreateShaderResourceView(
                    _qualityResolvedTexture,
                    qualityDescription,
                    qualityResolvedHandle);
                CpuDescriptorHandle qualityResolvedPairHandle = new(
                    start,
                    QualityResolvedSrvIndex + 1,
                    _shaderResourceDescriptorSize);
                _device.CreateShaderResourceView(
                    _qualityResolvedTexture,
                    qualityDescription,
                    qualityResolvedPairHandle);

                CpuDescriptorHandle swappedResolveHandle = new(
                    start,
                    QualitySwappedResolvePairSrvIndex,
                    _shaderResourceDescriptorSize);
                _device.CreateShaderResourceView(
                    _qualityIntermediateTexture,
                    qualityDescription,
                    swappedResolveHandle);
                CpuDescriptorHandle swappedResolveHistoryHandle = new(
                    start,
                    QualitySwappedResolvePairSrvIndex + 1,
                    _shaderResourceDescriptorSize);
                _device.CreateShaderResourceView(
                    _qualityResolvedTexture,
                    qualityDescription,
                    swappedResolveHistoryHandle);
                CpuDescriptorHandle swappedPostHandle = new(
                    start,
                    QualitySwappedPostPairSrvIndex,
                    _shaderResourceDescriptorSize);
                _device.CreateShaderResourceView(
                    _qualityHistoryTexture,
                    qualityDescription,
                    swappedPostHandle);
                CpuDescriptorHandle swappedPostPairHandle = new(
                    start,
                    QualitySwappedPostPairSrvIndex + 1,
                    _shaderResourceDescriptorSize);
                _device.CreateShaderResourceView(
                    _qualityHistoryTexture,
                    qualityDescription,
                    swappedPostPairHandle);
                return;
            }

            ID3D12Resource? captureInput =
                _usesNvidiaReadbackInterop
                    ? _nvidiaInputTexture
                    : _captureBridgeTexture;
            CpuDescriptorHandle singleCaptureHandle = new(
                start,
                QualitySingleHistoryPairSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                captureInput,
                description,
                singleCaptureHandle);
            CpuDescriptorHandle singleHistoryHandle = new(
                start,
                QualitySingleHistoryPairSrvIndex + 1,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _qualityHistoryTexture,
                qualityDescription,
                singleHistoryHandle);
            CpuDescriptorHandle singleSwappedCaptureHandle = new(
                start,
                QualitySingleSwappedPairSrvIndex,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                captureInput,
                description,
                singleSwappedCaptureHandle);
            CpuDescriptorHandle singleSwappedHistoryHandle = new(
                start,
                QualitySingleSwappedPairSrvIndex + 1,
                _shaderResourceDescriptorSize);
            _device.CreateShaderResourceView(
                _qualityResolvedTexture,
                qualityDescription,
                singleSwappedHistoryHandle);
        }
    }

    private void WaitForAllFrames()
    {
        ulong fenceValue = _nextFenceValue++;
        _commandQueue.Signal(_fence, fenceValue);
        _lastSubmittedFenceValue = fenceValue;
        WaitForFence(fenceValue);
    }

    private void WaitForFence(ulong value)
    {
        if (value == 0 || _fence.CompletedValue >= value)
            return;

        long waitStart = Stopwatch.GetTimestamp();
        _fence.SetEventOnCompletion(value, _fenceEvent).CheckError();
        bool signalled =
            _fenceEvent.WaitOne(GpuFenceWaitTimeoutMilliseconds);
        GpuWaitMilliseconds +=
            (Stopwatch.GetTimestamp() - waitStart) *
            1000.0 /
            Stopwatch.Frequency;
        if (!signalled)
        {
            throw new TimeoutException(
                "The GPU did not finish the queued frame within 500 milliseconds.");
        }
    }

    private static readonly Lazy<string> ShaderSource = new(LoadShaderSource);
    private static readonly ConcurrentDictionary<
        (string Defines, string Entry), ReadOnlyMemory<byte>> ShaderCache = new();

    private static ReadOnlyMemory<byte> CompileShader(string defines, string entry) =>
        ShaderCache.GetOrAdd((defines, entry), static key =>
            Compiler.Compile(key.Defines + ShaderSource.Value, key.Entry, "AdaptiveSpatial.hlsl",
                key.Entry == "VSMain" ? "vs_5_1" : "ps_5_1", ShaderFlags.OptimizationLevel3, EffectFlags.None));

    private static string LoadShaderSource()
    {
        Assembly assembly = typeof(GpuUpscaleRenderer).Assembly;
        string? resourceName = assembly
            .GetManifestResourceNames()
            .SingleOrDefault(name => name.EndsWith("AdaptiveSpatial.hlsl", StringComparison.Ordinal));
        if (resourceName is null)
            throw new InvalidOperationException("The embedded upscaling shader could not be found.");

        using Stream stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("The embedded upscaling shader could not be opened.");
        using StreamReader reader = new(stream);
        return reader.ReadToEnd();
    }

    private (ID3D12Resource Input, ID3D11Texture2D Target) CreateSharedBridge(
        int width, int height, Format format)
    {
        ResourceDescription description = ResourceDescription.Texture2D(
            format, (uint)width, (uint)height, 1, 1, 1, 0,
            ResourceFlags.AllowRenderTarget | ResourceFlags.AllowSimultaneousAccess);
        ID3D12Resource input = _device.CreateCommittedResource(
            new HeapProperties(HeapType.Default), HeapFlags.Shared, description, ResourceStates.Common);
        try
        {
            nint handle = _device.CreateSharedHandle(input, null, null!);
            try
            {
                using ID3D11Device1 capture = _captureDevice.QueryInterface<ID3D11Device1>();
                return (input, capture.OpenSharedResource1<ID3D11Texture2D>(handle));
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }
        catch
        {
            input.Dispose();
            throw;
        }
    }

    private bool ProbeD3D11SharedBridgeSupport()
    {
        try
        {
            var bridge = CreateSharedBridge(64, 64, Format.B8G8R8A8_UNorm);
            bridge.Target.Dispose();
            bridge.Input.Dispose();
            return true;
        }
        catch
        {
            return false;
        }
    }
    private bool SupportsNativeFp16()
    {
        FeatureDataD3D12Options4 options = default;
        return _device.CheckFeatureSupport(
                Vortice.Direct3D12.Feature.Options4,
                ref options) &&
            options.Native16BitShaderOpsSupported;
    }

    private static int GetDeviceRemovedReason(ID3D12Device device)
    {
        try
        {
            return device.DeviceRemovedReason.Code;
        }
        catch
        {
            return 0;
        }
    }

    private static int GetDeviceRemovedReason(ID3D11Device device)
    {
        try
        {
            return device.DeviceRemovedReason.Code;
        }
        catch
        {
            return 0;
        }
    }

    private static bool IsDeviceLossCode(int code) =>
        code is
            DxgiErrorDeviceRemoved or
            DxgiErrorDeviceHung or
            DxgiErrorDeviceReset or
            DxgiErrorDriverInternal;

    private static void Release(IDisposable? resource) =>
        resource?.Dispose();

    private void ReleaseNvidiaUpload()
    {
        if (_nvidiaUploadAddress != 0)
        {
            _nvidiaUploadBuffer?.Unmap(0);
            _nvidiaUploadAddress = 0;
        }
        Release(_nvidiaUploadBuffer);
        _nvidiaUploadBuffer = null;
    }

    private void ReleaseGraphicsResources()
    {
        Release(_captureBridgeTexture11);
        Release(_captureBridgeTexture);
        Release(_nvidiaReadbackTexture);
        Release(_nvidiaInputTexture);
        ReleaseNvidiaUpload();
        Release(_motionVectorTexture);
        Release(_motionVectorFilteredTexture);
        Release(_lumaPyramidCurrentTexture);
        Release(_lumaPyramidPreviousTexture);
        Release(_upscaledCurrentTexture);
        Release(_upscaledPreviousTexture);
        Release(_qualityIntermediateTexture);
        Release(_qualityHistoryTexture);
        Release(_qualityResolvedTexture);
        Release(_lumaDownsamplePipelineState);
        Release(_motionCoarsePipelineState);
        Release(_motionCoarseTexture);
        Release(_motionFilterPipelineState);
        Release(_motionEstimatePipelineState);
        Release(_presentPipelineState);
        Release(_frameGenerationPipelineState);
        Release(_qualityPostSpatialPipelineState);
        Release(_qualityTemporalPipelineState);
        Release(_sameAspectPipeline);
        Release(_pipelineState);
        Release(_rootSignature);
        Release(_interopFence);
        Release(_fence);
        Release(_historyCommandList);
        Release(_commandList);
        Release(_historyCommandAllocator);
        Release(_upscaleCommandAllocator);
        foreach (ID3D12CommandAllocator allocator in _commandAllocators)
            Release(allocator);
        foreach (ID3D12Resource backBuffer in _backBuffers)
            Release(backBuffer);
        Release(_directPresentPipelineState);
        if (_timestampAddress != 0)
        {
            _timestampReadback?.Unmap(0);
            _timestampAddress = 0;
        }
        Release(_timestampReadback);
        Release(_timestampHeap);
        Release(_shaderResourceHeap);
        Release(_renderTargetHeap);
        if (_frameLatencyWaitableObject != nint.Zero)
            NativeMethods.CloseHandle(_frameLatencyWaitableObject);
        Release(_swapChain);

        if (WinRtDevice is IDisposable disposableDevice)
            disposableDevice.Dispose();

        Release(_captureCompletionQuery);
        Release(_captureFence);
        Release(_captureContext4);
        Release(_captureContext);
        if (_captureBoostSamples > 0)
            TrySetCapturePriority(1, 0);
        Release(_captureDevice);
        Release(_commandQueue);
        Release(_device);
        Release(_factory);
        Release(_fenceEvent);
        if (_pacingTimer != nint.Zero)
            NativeMethods.CloseHandle(_pacingTimer);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            _disposed = true;
            try
            {
                WaitForAllFrames();
            }
            catch
            {
            }
            _captureContext.Flush();

            ReleaseGraphicsResources();
        }
    }

    private const uint HistoryScaleOffset = 3;
    private const uint OutputSizeOffset = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct UpscaleParameters
    {
        public System.Numerics.Vector2 TexelSize;
        public float PhaseOrGain;
        public float HistoryScale;
        public float OutputWidth;
        public float OutputHeight;
        public float SourceWidth;
        public float SourceHeight;
        public float CropLeft;
        public float CropTop;
        public float Sharpness;
        public float ReconstructionStrength;
        public float StretchToFill;
    }

    [DllImport(
        "d3d11.dll",
        EntryPoint = "D3D11CreateDevice",
        ExactSpelling = true)]
    private static extern int NativeD3D11CreateDevice(
        nint adapter,
        DriverType driverType,
        nint software,
        DeviceCreationFlags flags,
        [In] FeatureLevel[] featureLevels,
        uint featureLevelCount,
        uint sdkVersion,
        out nint device,
        out FeatureLevel selectedFeatureLevel,
        out nint immediateContext);
}
