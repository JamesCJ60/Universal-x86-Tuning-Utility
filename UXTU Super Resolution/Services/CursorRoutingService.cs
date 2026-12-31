using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.SuperResolution.Interop;
using Universal_x86_Tuning_Utility.SuperResolution.Models;

namespace Universal_x86_Tuning_Utility.SuperResolution.Services;

internal sealed class CursorRoutingService : IDisposable
{
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(8);
    private readonly TimeSpan _visibleInterval;
    private readonly int _hiddenCursorConfirmationSamples;
    private static readonly ShowSystemCursorProcedure?
        NativeShowSystemCursor = LoadShowSystemCursor();
    private readonly nint _sourceWindow;
    private readonly nint _sourceRoot;
    private readonly uint _sourceProcessId;
    private readonly MonitorDescriptor _monitor;
    private readonly bool _stretchToFill;
    private MouseCoordinateMapper _mapper;
    private readonly PresentationWindow _presentation;
    private readonly CursorOverlayWindow _cursorWindow = new();
    private readonly DispatcherTimer _timer;
    private NativeMethods.Win32Rect _sourceClient;
    private NativeMethods.Win32Rect _lastRealClip;
    private NativeMethods.Win32Rect _requestedClip;
    private bool _ownsClip;
    private bool _magnificationInitialised;
    private bool _systemCursorShown = true;
    private bool _isCaptured;
    private nint _lastCursor;
    private long _retryCursorAt;
    private BitmapSource? _cursorImage;
    private NativeMethods.IconInfo _iconInfo;
    private int _hiddenCursorSamples;
    private bool _customCursorVisible;
    private bool _disposed;

    public CursorRoutingService(
        nint sourceWindow,
        MonitorDescriptor monitor,
        PresentationWindow presentation,
        bool stretchToFill)
    {
        _sourceWindow = sourceWindow;
        _sourceRoot = NativeMethods.GetAncestor(
            sourceWindow,
            NativeMethods.GaRoot);
        NativeMethods.GetWindowThreadProcessId(
            sourceWindow,
            out _sourceProcessId);
        _monitor = monitor;
        _stretchToFill = stretchToFill;
        _presentation = presentation;
        int interval = Math.Clamp(1000 / Math.Max(1, monitor.RefreshRate), 4, 8);
        _visibleInterval = TimeSpan.FromMilliseconds(interval);
        _hiddenCursorConfirmationSamples = (int)Math.Ceiling(32.0 / interval);
        _timer = new DispatcherTimer(
            DefaultInterval,
            DispatcherPriority.Send,
            OnTimer,
            presentation.Dispatcher);
        _timer.Stop();
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!TryReadSourceClient(out _sourceClient))
        {
            throw new InvalidOperationException(
                "The source client area is unavailable for cursor routing.");
        }

        _mapper = new(_monitor, _sourceClient, _stretchToFill);
        _magnificationInitialised =
            NativeShowSystemCursor is null &&
            NativeMethods.MagInitialize();
        _presentation.SetInputTransparent(true);
        UpdateCaptureState();
        _timer.Start();
    }

    private void OnTimer(object? sender, EventArgs e) => UpdateCaptureState();

    private void UpdateCaptureState()
    {
        if (_disposed)
            return;

        if (!NativeMethods.IsWindow(_sourceWindow) || !IsSourceForeground() ||
            NativeMethods.IsIconic(_sourceWindow) || !TryReadSourceClient(out var currentClient))
        {
            if (_isCaptured)
                EndCapture(false);
            return;
        }

        if (!RectsEqual(currentClient, _sourceClient))
        {
            _sourceClient = currentClient;
            _mapper = new(_monitor, _sourceClient, _stretchToFill);
        }

        if (!_isCaptured)
        {
            if (!AreMouseButtonsPressed())
                BeginCapture();
            return;
        }

        ApplySourceClip();
        UpdateCursorImage();
    }

    private bool IsSourceForeground()
    {
        nint foreground = NativeMethods.GetForegroundWindow();
        if (foreground == nint.Zero)
            return false;

        if (foreground == _sourceWindow)
            return true;

        nint foregroundRoot = NativeMethods.GetAncestor(
            foreground,
            NativeMethods.GaRoot);
        if (foregroundRoot == _sourceRoot ||
            NativeMethods.IsChild(_sourceWindow, foreground))
        {
            return true;
        }

        NativeMethods.GetWindowThreadProcessId(
            foreground,
            out uint foregroundProcessId);
        return _sourceProcessId != 0 &&
               foregroundProcessId == _sourceProcessId;
    }

    private void BeginCapture()
    {
        if (!NativeMethods.GetCursorPos(
                out NativeMethods.Win32Point outputPosition))
        {
            return;
        }

        NativeMethods.Win32Point sourcePosition =
            _mapper.ToSource(outputPosition);
        _isCaptured = true;
        _lastCursor = nint.Zero;
        _retryCursorAt = 0;
        _hiddenCursorSamples = 0;
        _customCursorVisible = false;
        if (ApplySourceClip())
            NativeMethods.SetCursorPos(sourcePosition.X, sourcePosition.Y);
        UpdateCursorImage();
    }

    private void EndCapture(bool disposing)
    {
        NativeMethods.Win32Point outputPosition = default;
        bool restorePosition = disposing && _ownsClip && IsSourceForeground() && !AreMouseButtonsPressed();
        if (restorePosition && NativeMethods.GetCursorPos(out var sourcePosition))
            outputPosition = _mapper.ToOutput(sourcePosition);
        else
            restorePosition = false;

        _isCaptured = false;
        if (_timer.Interval != DefaultInterval)
            _timer.Interval = DefaultInterval;
        _hiddenCursorSamples = 0;
        _customCursorVisible = false;
        _cursorWindow.UpdateCursor(null, 0, 0, 0, 0, false);
        ShowSystemCursor(true);
        if (RestoreOwnedClip() && restorePosition)
            NativeMethods.SetCursorPos(outputPosition.X, outputPosition.Y);
    }

    private void UpdateCursorImage()
    {
        try
        {
            UpdateCursorOverlay();
        }
        catch (Exception error) when (error is ArgumentException or ExternalException or NotSupportedException)
        {
            UseSystemCursor();
        }
        TimeSpan interval = _customCursorVisible && !_systemCursorShown ? _visibleInterval : DefaultInterval;
        if (_timer.Interval != interval)
            _timer.Interval = interval;
    }

    private void UseSystemCursor()
    {
        _cursorImage = null;
        _retryCursorAt = Environment.TickCount64 + 250;
        ShowSystemCursor(true);
        _cursorWindow.UpdateCursor(null, 0, 0, 0, 0, false);
    }

    private void UpdateCursorOverlay()
    {
        NativeMethods.CursorInfo cursorInfo = NativeMethods.CursorInfo.Create();
        bool hasCursorInfo = NativeMethods.GetCursorInfo(ref cursorInfo);
        bool cursorReportedVisible =
            hasCursorInfo &&
            (cursorInfo.Flags & NativeMethods.CursorShowing) != 0 &&
            cursorInfo.Cursor != nint.Zero;
        if (cursorReportedVisible)
        {
            _hiddenCursorSamples = 0;
            _customCursorVisible = true;
        }
        else
        {
            _hiddenCursorSamples = Math.Min(
                _hiddenCursorConfirmationSamples,
                _hiddenCursorSamples + 1);
            if (_hiddenCursorSamples >=
                _hiddenCursorConfirmationSamples)
            {
                _customCursorVisible = false;
            }
        }

        if (cursorReportedVisible && (cursorInfo.Cursor != _lastCursor ||
            (_cursorImage is null && Environment.TickCount64 >= _retryCursorAt)))
        {
            LoadCursor(cursorInfo.Cursor);
            if (_cursorImage is null)
            {
                UseSystemCursor();
                return;
            }
        }

        ShowSystemCursor(_cursorImage is null);
        if (!_customCursorVisible || _cursorImage is null || _systemCursorShown)
        {
            _cursorWindow.UpdateCursor(null, 0, 0, 0, 0, false);
            return;
        }

        NativeMethods.Win32Point sourcePosition = cursorInfo.ScreenPosition;
        if (!hasCursorInfo && !NativeMethods.GetCursorPos(out sourcePosition))
            return;

        NativeMethods.Win32Point outputPosition = _mapper.ToOutput(sourcePosition);
        if (!_cursorWindow.UpdateCursor(
            _cursorImage,
            outputPosition.X - _iconInfo.HotspotX,
            outputPosition.Y - _iconInfo.HotspotY,
            _cursorImage.PixelWidth,
            _cursorImage.PixelHeight,
            true))
        {
            UseSystemCursor();
        }
    }

    private void LoadCursor(nint cursor)
    {
        _lastCursor = cursor;
        _cursorImage = null;
        _iconInfo = default;
        if (cursor == nint.Zero ||
            !NativeMethods.GetIconInfo(cursor, out NativeMethods.IconInfo info))
        {
            return;
        }

        try
        {
            BitmapSource image =
                Imaging.CreateBitmapSourceFromHIcon(
                    cursor,
                    Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
            image.Freeze();
            _cursorImage = image;
            _iconInfo = info;
        }
        finally
        {
            if (info.ColourBitmap != nint.Zero)
                NativeMethods.DeleteObject(info.ColourBitmap);
            if (info.MaskBitmap != nint.Zero)
                NativeMethods.DeleteObject(info.MaskBitmap);
        }
    }

    private void ShowSystemCursor(bool show)
    {
        if (_systemCursorShown == show)
            return;

        if (NativeShowSystemCursor is not null)
        {
            NativeShowSystemCursor(show);
            _systemCursorShown = show;
        }
        else if (_magnificationInitialised &&
            NativeMethods.MagShowSystemCursor(show))
        {
            _systemCursorShown = show;
        }
    }

    private static ShowSystemCursorProcedure? LoadShowSystemCursor()
    {
        if (!NativeLibrary.TryLoad("user32.dll", out nint library) ||
            !NativeLibrary.TryGetExport(
                library,
                "ShowSystemCursor",
                out nint procedure))
        {
            return null;
        }

        return Marshal.GetDelegateForFunctionPointer<
            ShowSystemCursorProcedure>(procedure);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ShowSystemCursorProcedure(
        [MarshalAs(UnmanagedType.Bool)] bool show);

    private static bool AreMouseButtonsPressed() =>
        IsKeyPressed(NativeMethods.VkLeftButton) ||
        IsKeyPressed(NativeMethods.VkRightButton) ||
        IsKeyPressed(NativeMethods.VkMiddleButton) ||
        IsKeyPressed(NativeMethods.VkXButton1) ||
        IsKeyPressed(NativeMethods.VkXButton2);

    private static bool IsKeyPressed(int virtualKey) =>
        (NativeMethods.GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private bool ApplySourceClip()
    {
        if (!NativeMethods.GetClipCursor(out var currentClip))
            return false;

        if (_ownsClip && RectsEqual(currentClip, _lastRealClip))
        {
            if (RectsEqual(_requestedClip, _sourceClient))
                return true;
        }
        else
        {
            _ownsClip = false;
            if (!NativeMethods.IsVirtualDesktop(currentClip))
                return false;
        }

        if (AreMouseButtonsPressed() || !NativeMethods.ClipCursor(in _sourceClient))
            return false;

        _ownsClip = true;
        _requestedClip = _sourceClient;
        if (!NativeMethods.GetClipCursor(out _lastRealClip))
            _lastRealClip = _sourceClient;
        return true;
    }

    private bool RestoreOwnedClip()
    {
        if (!_ownsClip)
            return false;

        _ownsClip = false;
        _requestedClip = default;
        return NativeMethods.GetClipCursor(out var currentClip) &&
            RectsEqual(currentClip, _lastRealClip) && NativeMethods.ClipCursor(nint.Zero);
    }

    private bool TryReadSourceClient(out NativeMethods.Win32Rect client)
    {
        client = default;
        if (!NativeMethods.GetClientRect(
                _sourceWindow,
                out NativeMethods.Win32Rect localClient))
        {
            return false;
        }

        NativeMethods.Win32Point topLeft = new();
        if (!NativeMethods.ClientToScreen(_sourceWindow, ref topLeft))
            return false;

        client = new NativeMethods.Win32Rect
        {
            Left = topLeft.X,
            Top = topLeft.Y,
            Right = topLeft.X + localClient.Width,
            Bottom = topLeft.Y + localClient.Height
        };
        return client.Width > 0 && client.Height > 0;
    }

    private static bool RectsEqual(
        NativeMethods.Win32Rect left,
        NativeMethods.Win32Rect right) =>
        left.Left == right.Left &&
        left.Top == right.Top &&
        left.Right == right.Right &&
        left.Bottom == right.Bottom;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _timer.Stop();
        if (_isCaptured)
            EndCapture(true);
        else
        {
            ShowSystemCursor(true);
            RestoreOwnedClip();
        }

        _cursorWindow.Dispose();
        if (_magnificationInitialised)
        {
            NativeMethods.MagUninitialize();
            _magnificationInitialised = false;
        }
    }
}
