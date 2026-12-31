using System.Runtime.InteropServices;
using Universal_x86_Tuning_Utility.SuperResolution.Interop;

namespace Universal_x86_Tuning_Utility.SuperResolution.Graphics;

internal readonly record struct CaptureRegion(
    int Left,
    int Top,
    int Width,
    int Height)
{
    public static CaptureRegion Full(int width, int height) =>
        new(0, 0, Math.Max(1, width), Math.Max(1, height));

    public CaptureRegion ClampTo(int textureWidth, int textureHeight)
    {
        int left = Math.Clamp(Left, 0, Math.Max(0, textureWidth - 1));
        int top = Math.Clamp(Top, 0, Math.Max(0, textureHeight - 1));
        int right = Math.Clamp(
            Left + Width,
            left + 1,
            Math.Max(left + 1, textureWidth));
        int bottom = Math.Clamp(
            Top + Height,
            top + 1,
            Math.Max(top + 1, textureHeight));
        return new CaptureRegion(left, top, right - left, bottom - top);
    }
}

internal static class CaptureRegionResolver
{
    public static CaptureRegion Resolve(
        nint window,
        int textureWidth,
        int textureHeight)
    {
        CaptureRegion full = CaptureRegion.Full(textureWidth, textureHeight);
        if (!NativeMethods.GetClientRect(
                window,
                out NativeMethods.Win32Rect clientRectangle) ||
            clientRectangle.Width <= 0 ||
            clientRectangle.Height <= 0)
        {
            return full;
        }

        if (clientRectangle.Width == textureWidth && clientRectangle.Height == textureHeight)
            return full;

        NativeMethods.Win32Point clientTopLeft = new()
        {
            X = clientRectangle.Left,
            Y = clientRectangle.Top
        };
        NativeMethods.Win32Point clientBottomRight = new()
        {
            X = clientRectangle.Right,
            Y = clientRectangle.Bottom
        };
        if (!NativeMethods.ClientToScreen(window, ref clientTopLeft) ||
            !NativeMethods.ClientToScreen(window, ref clientBottomRight))
        {
            return full;
        }

        NativeMethods.Win32Rect captureBounds = default;
        int bestDistance = int.MaxValue;
        if (NativeMethods.GetWindowRect(
                window,
                out NativeMethods.Win32Rect windowRectangle) &&
            windowRectangle.Width > 0 &&
            windowRectangle.Height > 0)
        {
            captureBounds = windowRectangle;
            bestDistance = Math.Abs(windowRectangle.Width - textureWidth) +
                           Math.Abs(windowRectangle.Height - textureHeight);
        }

        if (bestDistance != 0 && NativeMethods.DwmGetWindowAttribute(
                window,
                NativeMethods.DwmwaExtendedFrameBounds,
                out NativeMethods.Win32Rect extendedFrame,
                Marshal.SizeOf<NativeMethods.Win32Rect>()) >= 0 &&
            extendedFrame.Width > 0 &&
            extendedFrame.Height > 0)
        {
            int distance = Math.Abs(extendedFrame.Width - textureWidth) +
                           Math.Abs(extendedFrame.Height - textureHeight);
            if (distance < bestDistance)
                captureBounds = extendedFrame;
        }

        if (captureBounds.Width <= 0)
            return full;

        double scaleX = textureWidth / (double)captureBounds.Width;
        double scaleY = textureHeight / (double)captureBounds.Height;
        int left = (int)Math.Round(
            (clientTopLeft.X - captureBounds.Left) * scaleX);
        int top = (int)Math.Round(
            (clientTopLeft.Y - captureBounds.Top) * scaleY);
        int right = (int)Math.Round(
            (clientBottomRight.X - captureBounds.Left) * scaleX);
        int bottom = (int)Math.Round(
            (clientBottomRight.Y - captureBounds.Top) * scaleY);

        if (right <= left || bottom <= top)
            return full;

        return new CaptureRegion(
            left,
            top,
            right - left,
            bottom - top).ClampTo(textureWidth, textureHeight);
    }
}
