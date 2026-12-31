using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;
using System;
using System.Diagnostics;
using System.Threading;

namespace Universal_x86_Tuning_Utility.Services.Performance
{
    internal sealed class FpsTraceProcessor : IDisposable
    {
        private static readonly Guid DxgiProvider = Guid.Parse("{CA11C036-0102-4A2D-A6AD-F03CFED5D3C9}");
        private static readonly Guid DxgKrnlProvider = Guid.Parse("{802EC45A-1E99-4B83-9920-87C98277BA9D}");
        private const string Win32kProvider = "Microsoft-Windows-Win32k";
        private const ulong DxgKrnlPresentKeyword = 0x0000040000000000UL;
        private const ulong Win32kGraphicsKeyword = 0x0000000000080000UL;
        private readonly object _targetLock = new();
        private FrameTimestampBuffer? _frames;
        private double _lastTimestamp = double.NegativeInfinity;
        private TraceEventSession? _session;
        private ETWTraceEventSource? _source;
        private Thread? _traceThread;
        private int _targetProcessId;

        public void Flush()
        {
            try { _session?.Flush(); }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Serilog.Log.Debug(ex, "Could not flush the FPS trace");
            }
        }

        public int TargetProcessId
        {
            get => Volatile.Read(ref _targetProcessId);
            set
            {
                if (value == TargetProcessId) return;
                lock (_targetLock)
                {
                    _frames?.Clear();
                    _lastTimestamp = double.NegativeInfinity;
                    Volatile.Write(ref _targetProcessId, value);
                }
            }
        }

        public void Start()
        {
            if (_session is not null)
                return;

            _session = new TraceEventSession($"UXTU-FPS-{Environment.ProcessId}-{Guid.NewGuid():N}") { StopOnDispose = true };
            var source = _source = _session.Source;
            source.Dynamic.All += OnEvent;
            _session.EnableProvider(DxgiProvider, TraceEventLevel.Verbose, ulong.MaxValue);
            try
            {
                _session.EnableProvider(DxgKrnlProvider, TraceEventLevel.Informational, DxgKrnlPresentKeyword);
            }
            catch (Exception ex)
            {
                Serilog.Log.Debug(ex, "Kernel presentation events are unavailable");
            }
            try
            {
                _session.EnableProvider(Win32kProvider, TraceEventLevel.Verbose, Win32kGraphicsKeyword);
            }
            catch
            {
            }
            _traceThread = new Thread(() =>
            {
                try { source.Process(); }
                catch (Exception ex) { Serilog.Log.Debug(ex, "FPS trace stopped"); }
            })
            {
                IsBackground = true,
                Name = "UXTU FPS trace"
            };
            _traceThread.Start();
        }

        public FrameStatistics GetStatistics(int processId)
        {
            FrameTimestampBuffer? buffer;
            lock (_targetLock)
                buffer = processId > 0 && processId == _targetProcessId ? _frames : null;
            return buffer?.Calculate(Stopwatch.GetTimestamp() * 1000d / Stopwatch.Frequency) ?? default;
        }

        private void OnEvent(TraceEvent data)
        {
            int targetPid = TargetProcessId;
            if (targetPid <= 0 || data.ProcessID != targetPid)
                return;

            var provider = data.ProviderGuid;
            bool isDxgi = provider == DxgiProvider;
            if (isDxgi)
            {
                if ((int)data.ID != 42) return;
            }
            else if (provider == DxgKrnlProvider)
            {
                if (data.TaskName?.Contains("Present", StringComparison.OrdinalIgnoreCase) != true &&
                    data.TaskName?.Contains("Flip", StringComparison.OrdinalIgnoreCase) != true &&
                    data.EventName?.Contains("Present", StringComparison.OrdinalIgnoreCase) != true) return;
            }
            else if (data.ProviderName?.Contains("Win32k", StringComparison.OrdinalIgnoreCase) != true ||
                     (data.TaskName?.Contains("Swap", StringComparison.OrdinalIgnoreCase) != true &&
                      data.TaskName?.Contains("Present", StringComparison.OrdinalIgnoreCase) != true &&
                      data.EventName?.Contains("Swap", StringComparison.OrdinalIgnoreCase) != true)) return;

            ulong chain = 0;
            if (isDxgi)
            {
                try
                {
                    var flags = data.PayloadByName("Flags");
                    if ((Unsigned(flags) & 1) != 0) return;
                    chain = Unsigned(data.PayloadByName("pIDXGISwapChain"));
                }
                catch (ArgumentException)
                {
                }
            }

            double timestamp = data.TimeStampQPC * 1000d / Stopwatch.Frequency;
            RecordFrame(targetPid, timestamp, chain, isDxgi);
        }

        private void RecordFrame(int processId, double timestamp, ulong chain, bool isDxgi)
        {
            lock (_targetLock)
            {
                if (processId != _targetProcessId) return;
                var buffer = _frames ??= new FrameTimestampBuffer();
                if (isDxgi) buffer.HasDxgiEvents = true;
                else if (buffer.HasDxgiEvents) return;
                if (timestamp - _lastTimestamp < 0.2) return;

                _lastTimestamp = timestamp;
                buffer.Add(timestamp, chain);
            }
        }

        private static ulong Unsigned(object? value) => value switch
        {
            ulong number => number,
            long number => unchecked((ulong)number),
            uint number => number,
            int number => unchecked((uint)number),
            UIntPtr pointer => pointer.ToUInt64(),
            IntPtr pointer => unchecked((ulong)pointer.ToInt64()),
            _ => 0
        };

        public void Stop()
        {
            TraceEventSession? session = Interlocked.Exchange(ref _session, null);
            if (session is null)
                return;

            if (_source != null)
            {
                _source.Dynamic.All -= OnEvent;
                _source = null;
            }
            session.Dispose();
            Thread? traceThread = Interlocked.Exchange(ref _traceThread, null);
            if (traceThread is not null && traceThread != Thread.CurrentThread)
                traceThread.Join(TimeSpan.FromSeconds(1));
            TargetProcessId = 0;
            _frames = null;
        }

        public void Dispose() => Stop();
    }
}
