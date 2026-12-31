using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace Universal_x86_Tuning_Utility.Services;

internal enum ControllerButton
{
    Up, Down, Left, Right, Accept, Back, PreviousPage, NextPage, PreviousTab, NextTab
}

internal sealed class ControllerInput : IDisposable
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromSeconds(1);
    private readonly Window _window;
    private readonly Action<ControllerButton> _handle;
    private readonly DispatcherTimer _timer;
    private readonly ButtonState[] _pads = new ButtonState[4];
    private long _nextScan;
    private bool _connected;
    private bool _checkGameBar = true;
    private int _owner = -1;

    internal event Action? ControlLost;

    internal ControllerInput(Window window, Action<ControllerButton> handle)
    {
        _window = window;
        _handle = handle;
        _timer = new DispatcherTimer(DispatcherPriority.Input, window.Dispatcher);
        _timer.Tick += Poll;
        window.Activated += OnActivityChanged;
        window.Deactivated += OnActivityChanged;
        window.StateChanged += OnActivityChanged;
        window.IsVisibleChanged += OnAvailabilityChanged;
        window.IsEnabledChanged += OnAvailabilityChanged;
        window.Closed += OnClosed;
        UpdateActivity();
    }

    private void OnClosed(object? sender, EventArgs e) => Dispose();
    private void OnActivityChanged(object? sender, EventArgs e) => UpdateActivity();
    private void OnAvailabilityChanged(object sender, DependencyPropertyChangedEventArgs e) => UpdateActivity();

    private void UpdateActivity()
    {
        if (!_window.IsActive || !_window.IsVisible || !_window.IsEnabled || _window.WindowState == WindowState.Minimized)
        {
            _timer.Stop();
            Array.Clear(_pads);
            _nextScan = 0;
            _connected = false;
            ReleaseControl();
        }
        else if (!_timer.IsEnabled)
        {
            _timer.Interval = PollInterval;
            _timer.Start();
        }
    }

    private void Poll(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        bool scan = !_connected || now >= _nextScan;
        if (scan) _nextScan = now + (long)ScanInterval.TotalMilliseconds;
        bool connected = false;
        int slot = -1;
        ControllerButton? command = null;
        for (int index = 0; index < _pads.Length; index++)
        {
            ref ButtonState pad = ref _pads[index];
            if (!scan && !pad.Connected) continue;
            XInputState state;
            try
            {
                if (XInputGetState(index, out state) != 0)
                {
                    pad = default;
                    continue;
                }
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                Dispose();
                return;
            }
            connected = true;
            var button = pad.Update(state.Buttons, state.LeftTrigger, state.RightTrigger, state.LeftX, state.LeftY, now);
            if (!command.HasValue && button.HasValue)
            {
                command = button;
                slot = index;
            }
        }

        var interval = connected ? PollInterval : ScanInterval;
        if (_timer.Interval != interval) _timer.Interval = interval;
        _connected = connected;
        Dispatch(slot, command);
    }

    private void Dispatch(int slot, ControllerButton? command)
    {
        if (_owner >= 0 && (!_pads[_owner].Connected || slot >= 0 && slot != _owner))
            ReleaseControl();
        if (!command.HasValue) return;
        if (_checkGameBar)
        {
            try
            {
                if (Windows.Gaming.UI.GameBar.IsInputRedirected)
                {
                    ReleaseControl();
                    return;
                }
            }
            catch (Exception error) when (error is COMException or TypeLoadException or UnauthorizedAccessException)
            {
                _checkGameBar = false;
            }
        }
        _owner = slot;
        _handle(command.Value);
    }

    private void ReleaseControl()
    {
        if (_owner < 0) return;
        _owner = -1;
        ControlLost?.Invoke();
    }

    public void Dispose()
    {
        _timer.Stop();
        _timer.Tick -= Poll;
        _window.Activated -= OnActivityChanged;
        _window.Deactivated -= OnActivityChanged;
        _window.StateChanged -= OnActivityChanged;
        _window.IsVisibleChanged -= OnAvailabilityChanged;
        _window.IsEnabledChanged -= OnAvailabilityChanged;
        _window.Closed -= OnClosed;
    }

    internal struct ButtonState
    {
        private const int LeftShoulder = 0x100, RightShoulder = 0x200;
        private const int A = 0x1000, B = 0x2000;
        private const int LeftTrigger = 1 << 16, RightTrigger = 1 << 17;
        private int _held;
        private ControllerButton? _direction, _stick;
        private long _nextRepeat;

        internal bool Connected { get; private set; }

        internal ControllerButton? Update(ushort buttons, byte leftTrigger, byte rightTrigger, short leftX, short leftY, long now)
        {
            int held = buttons & (A | B | LeftShoulder | RightShoulder);
            if (leftTrigger >= ((_held & LeftTrigger) != 0 ? 40 : 96)) held |= LeftTrigger;
            if (rightTrigger >= ((_held & RightTrigger) != 0 ? 40 : 96)) held |= RightTrigger;
            int pressed = held & ~_held;
            _held = held;
            var direction = ReadDirection(buttons, leftX, leftY);
            bool moved = direction != _direction;
            _direction = direction;

            if (!Connected)
            {
                Connected = true;
                _nextRepeat = long.MaxValue;
                return null;
            }

            if (pressed != 0)
            {
                _nextRepeat = long.MaxValue;
                return pressed switch
                {
                    A when (held & B) == 0 => ControllerButton.Accept,
                    B when (held & A) == 0 => ControllerButton.Back,
                    LeftShoulder when (held & RightShoulder) == 0 => ControllerButton.PreviousPage,
                    RightShoulder when (held & LeftShoulder) == 0 => ControllerButton.NextPage,
                    LeftTrigger when (held & RightTrigger) == 0 => ControllerButton.PreviousTab,
                    RightTrigger when (held & LeftTrigger) == 0 => ControllerButton.NextTab,
                    _ => null
                };
            }

            if (!direction.HasValue || !moved && now < _nextRepeat) return null;
            _nextRepeat = now + (moved ? 350 : 100);
            return direction;
        }

        private ControllerButton? ReadDirection(ushort buttons, short x, short y)
        {
            int dpad = buttons & 15;
            if (dpad != 0)
            {
                _stick = null;
                if ((dpad & 3) == 3 || (dpad & 12) == 12) return null;
                if ((dpad & 1) != 0) return ControllerButton.Up;
                if ((dpad & 2) != 0) return ControllerButton.Down;
                return (dpad & 4) != 0 ? ControllerButton.Left : ControllerButton.Right;
            }

            int horizontal = Math.Abs((int)x), vertical = Math.Abs((int)y);
            if (Math.Max(horizontal, vertical) < (_stick.HasValue ? 8000 : 14000))
                _stick = null;
            else
            {
                bool useHorizontal = _stick.HasValue && Math.Abs(horizontal - vertical) < 3000
                    ? _stick is ControllerButton.Left or ControllerButton.Right
                    : horizontal > vertical;
                if (useHorizontal) _stick = x < 0 ? ControllerButton.Left : ControllerButton.Right;
                else _stick = y < 0 ? ControllerButton.Down : ControllerButton.Up;
            }
            return _stick;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct XInputState
    {
        [FieldOffset(4)] public ushort Buttons;
        [FieldOffset(6)] public byte LeftTrigger;
        [FieldOffset(7)] public byte RightTrigger;
        [FieldOffset(8)] public short LeftX;
        [FieldOffset(10)] public short LeftY;
    }

    [DllImport("xinput1_4.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int XInputGetState(int index, out XInputState state);
}
