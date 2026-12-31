using Universal_x86_Tuning_Utility.SuperResolution.Interop;
using Universal_x86_Tuning_Utility.SuperResolution.Models;

namespace Universal_x86_Tuning_Utility.SuperResolution.Services;

internal sealed class SourceWindowController
{
    private nint _window;
    private NativeMethods.WindowPlacement _originalPlacement;
    private NativeMethods.Win32Rect _originalBounds;
    private bool _captured;
    private bool _resized;

    public SourceWindowController(nint window)
    {
        _window = window;
    }

    public void UseCurrentWindow(nint window)
    {
        if (!NativeMethods.IsWindow(window))
            throw new InvalidOperationException("The selected window is no longer available.");

        _window = window;
    }

    public bool Activate()
    {
        if (!NativeMethods.IsWindow(_window))
            return false;

        nint foreground = NativeMethods.GetForegroundWindow();
        if (foreground == _window)
            return true;

        if (foreground != nint.Zero)
            return false;

        NativeMethods.SetForegroundWindow(_window);
        return NativeMethods.GetForegroundWindow() == _window;
    }

    public void ResizeForScale(
        MonitorDescriptor monitor,
        double? scaleFactor,
        int? customWidth,
        int? customHeight)
    {
        if (!NativeMethods.IsWindow(_window))
            throw new InvalidOperationException("The selected window is no longer available.");

        _originalPlacement = NativeMethods.WindowPlacement.Create();
        if (!NativeMethods.GetWindowPlacement(_window, ref _originalPlacement) ||
            !NativeMethods.GetWindowRect(_window, out _originalBounds))
        {
            throw new InvalidOperationException("The selected window geometry could not be read.");
        }

        _captured = true;
        if (scaleFactor is null &&
            (customWidth is null || customHeight is null))
        {
            return;
        }

        if (_originalPlacement.ShowCommand == 3)
        {
            NativeMethods.ShowWindow(_window, NativeMethods.SwRestore);
            _resized = true;
        }

        int clientWidth = customWidth ??
            Math.Max(
                320,
                (int)Math.Round(
                    monitor.Width *
                    scaleFactor!.Value));
        int clientHeight = customHeight ??
            Math.Max(
                180,
                (int)Math.Round(
                    monitor.Height *
                    scaleFactor!.Value));
        if (clientWidth is < 320 ||
            clientHeight is < 180 ||
            clientWidth > monitor.Width ||
            clientHeight > monitor.Height)
        {
            throw new InvalidOperationException(
                $"The render resolution must be between 320   180 and {monitor.Width}   {monitor.Height}.");
        }

        uint style = unchecked((uint)NativeMethods.GetWindowLongPtr(_window, NativeMethods.GwlStyle).ToInt64());
        uint extendedStyle = unchecked((uint)NativeMethods.GetWindowLongPtr(_window, NativeMethods.GwlExStyle).ToInt64());
        uint dpi = NativeMethods.GetDpiForWindow(_window);
        if (dpi == 0)
            dpi = 96;

        NativeMethods.Win32Rect adjusted = new()
        {
            Right = clientWidth,
            Bottom = clientHeight
        };

        if (!NativeMethods.AdjustWindowRectExForDpi(ref adjusted, style, false, extendedStyle, dpi))
            throw new InvalidOperationException("Windows could not calculate the requested source size.");

        int outerWidth = adjusted.Width;
        int outerHeight = adjusted.Height;
        int x = monitor.WorkArea.Left + Math.Max(0, (monitor.WorkArea.Width - outerWidth) / 2);
        int y = monitor.WorkArea.Top + Math.Max(0, (monitor.WorkArea.Height - outerHeight) / 2);

        if (!NativeMethods.SetWindowPos(
                _window,
                nint.Zero,
                x,
                y,
                outerWidth,
                outerHeight,
                NativeMethods.SwpNoActivate |
                NativeMethods.SwpNoZOrder |
                NativeMethods.SwpFrameChanged |
                NativeMethods.SwpShowWindow))
        {
            throw new InvalidOperationException("The selected application rejected the requested source resolution.");
        }

        _resized = true;
    }

    public void Restore()
    {
        if (!_captured || !NativeMethods.IsWindow(_window))
            return;

        if (_resized)
        {
            NativeMethods.SetWindowPlacement(_window, in _originalPlacement);
            NativeMethods.SetWindowPos(
                _window,
                nint.Zero,
                _originalBounds.Left,
                _originalBounds.Top,
                _originalBounds.Width,
                _originalBounds.Height,
                NativeMethods.SwpNoActivate |
                NativeMethods.SwpNoZOrder |
                NativeMethods.SwpFrameChanged);
        }

        _captured = false;
        _resized = false;
    }
}
