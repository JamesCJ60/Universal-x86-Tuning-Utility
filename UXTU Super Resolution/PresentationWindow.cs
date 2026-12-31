using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Universal_x86_Tuning_Utility.SuperResolution.Interop;
using Universal_x86_Tuning_Utility.SuperResolution.Models;

namespace Universal_x86_Tuning_Utility.SuperResolution;

public sealed class PresentationWindow : IDisposable
{
    private const string WindowClassName =
        "UXTU.SuperResolution.CompositionHost";
    private const uint WsPopup = 0x80000000;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoRedirectionBitmap = 0x00200000;
    private const uint WsExNoActivate = 0x08000000;
    private const uint LwaAlpha = 0x00000002;
    private const uint WmMouseActivate = 0x0021;
    private const uint WmNcHitTest = 0x0084;
    private const int MaNoActivate = 3;
    private const int HtTransparent = -1;

    public static bool OutputIsLayered { get; private set; }

    private static readonly object RegistrationLock = new();
    private static readonly NativeMethods.WindowProcedure WindowProcedure =
        ProcessWindowMessage;
    private static bool _classRegistered;

    private readonly MonitorDescriptor _monitor;
    private readonly Dispatcher _dispatcher;
    private nint _handle;

    public PresentationWindow(
        MonitorDescriptor monitor)
    {
        _monitor = monitor;
        _dispatcher = Dispatcher.CurrentDispatcher;
    }

    public bool IncludeInScreenshots { get; init; }
    public nint Handle => _handle;
    public Dispatcher Dispatcher => _dispatcher;

    public void Show()
    {
        if (_handle != nint.Zero)
            return;

        EnsureWindowClass();
        nint instance = NativeMethods.GetModuleHandle(null);
        OutputIsLayered = true;
        _handle = NativeMethods.CreateWindowEx(
            WsExLayered |
            WsExTransparent |
            WsExToolWindow |
            WsExNoRedirectionBitmap |
            WsExNoActivate,
            WindowClassName,
            "UXTU Super Resolution Output",
            WsPopup,
            _monitor.Bounds.Left,
            _monitor.Bounds.Top,
            _monitor.Width,
            _monitor.Height,
            nint.Zero,
            nint.Zero,
            instance,
            nint.Zero);
        if (_handle == nint.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        if (!NativeMethods.SetLayeredWindowAttributes(
                _handle,
                0,
                byte.MaxValue,
                LwaAlpha))
        {
            int error = Marshal.GetLastWin32Error();
            Dispose();
            throw new Win32Exception(error);
        }

        if (!IncludeInScreenshots)
            NativeMethods.SetWindowDisplayAffinity(Handle, NativeMethods.WdaExcludeFromCapture);
        NativeMethods.SetWindowPos(
            Handle,
            NativeMethods.HwndTopmost,
            _monitor.Bounds.Left,
            _monitor.Bounds.Top,
            _monitor.Width,
            _monitor.Height,
            NativeMethods.SwpNoActivate |
            NativeMethods.SwpShowWindow |
            NativeMethods.SwpFrameChanged);
    }

    public void EnsureTopmost()
    {
        if (_handle == nint.Zero)
            return;

        NativeMethods.SetWindowPos(
            _handle,
            NativeMethods.HwndTopmost,
            _monitor.Bounds.Left,
            _monitor.Bounds.Top,
            _monitor.Width,
            _monitor.Height,
            NativeMethods.SwpNoActivate |
            NativeMethods.SwpShowWindow);
    }

    private static void EnsureWindowClass()
    {
        if (_classRegistered)
            return;

        lock (RegistrationLock)
        {
            if (_classRegistered)
                return;

            NativeMethods.WindowClassEx windowClass = new()
            {
                Size = Marshal.SizeOf<NativeMethods.WindowClassEx>(),
                Instance = NativeMethods.GetModuleHandle(null),
                WindowProcedure = WindowProcedure,
                ClassName = WindowClassName
            };
            if (NativeMethods.RegisterClassEx(in windowClass) == 0 &&
                Marshal.GetLastWin32Error() !=
                NativeMethods.ErrorClassAlreadyExists)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            _classRegistered = true;
        }
    }

    private static nint ProcessWindowMessage(
        nint window,
        uint message,
        nint wParam,
        nint lParam)
    {
        if (message == WmMouseActivate)
            return new nint(MaNoActivate);
        if (message == WmNcHitTest)
            return new nint(HtTransparent);

        return NativeMethods.DefWindowProc(
            window,
            message,
            wParam,
            lParam);
    }

    public void SetInputTransparent(bool transparent)
    {
        if (_handle == nint.Zero)
            return;

        long style = NativeMethods.GetWindowLongPtr(
            _handle,
            NativeMethods.GwlExStyle).ToInt64();
        long newStyle = transparent
            ? style | WsExTransparent
            : style & ~WsExTransparent;
        if (newStyle == style)
            return;

        NativeMethods.SetWindowLongPtr(
            _handle,
            NativeMethods.GwlExStyle,
            new nint(newStyle));
    }

    public void Close() => Dispose();

    public void Dispose()
    {
        nint handle = _handle;
        if (handle == nint.Zero)
            return;

        _handle = nint.Zero;
        NativeMethods.DestroyWindow(handle);
    }
}
