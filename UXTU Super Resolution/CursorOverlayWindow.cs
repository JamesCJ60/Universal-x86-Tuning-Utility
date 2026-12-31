using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Universal_x86_Tuning_Utility.SuperResolution.Interop;

namespace Universal_x86_Tuning_Utility.SuperResolution;

internal sealed class CursorOverlayWindow : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoActivate = 0x08000000;
    private const int SwHide = 0;
    private const int SwShowNoActivate = 4;
    private const uint DibRgbColours = 0;
    private const uint UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0;
    private const byte AcSrcAlpha = 1;

    private nint _handle;
    private nint _memoryDeviceContext;
    private nint _bitmap;
    private nint _previousBitmap;
    private BitmapSource? _loadedImage;
    private int _bitmapWidth;
    private int _bitmapHeight;
    private int _lastX;
    private int _lastY;
    private bool _imageUploaded;
    private bool _visible;
    private bool _disposed;

    public CursorOverlayWindow()
    {
        _handle = NativeMethods.CreateWindowEx(
            WsExTopmost |
            WsExTransparent |
            WsExToolWindow |
            WsExLayered |
            WsExNoActivate,
            "STATIC",
            "UXTU cursor",
            WsPopup,
            0,
            0,
            1,
            1,
            nint.Zero,
            nint.Zero,
            NativeMethods.GetModuleHandle(null),
            nint.Zero);
        if (_handle == nint.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        NativeMethods.SetWindowDisplayAffinity(
            _handle,
            NativeMethods.WdaExcludeFromCapture);
        nint screenDeviceContext = NativeMethods.GetDC(nint.Zero);
        try
        {
            _memoryDeviceContext =
                NativeMethods.CreateCompatibleDC(screenDeviceContext);
        }
        finally
        {
            if (screenDeviceContext != nint.Zero)
            {
                NativeMethods.ReleaseDC(
                    nint.Zero,
                    screenDeviceContext);
            }
        }

        if (_memoryDeviceContext == nint.Zero)
        {
            Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }
    }

    public bool UpdateCursor(
        BitmapSource? image,
        int screenX,
        int screenY,
        int pixelWidth,
        int pixelHeight,
        bool visible)
    {
        if (_disposed)
            return false;

        if (!visible ||
            image is null ||
            pixelWidth <= 0 ||
            pixelHeight <= 0)
        {
            if (_visible)
            {
                NativeMethods.ShowWindow(_handle, SwHide);
                _visible = false;
            }

            return true;
        }

        if (!ReferenceEquals(_loadedImage, image) ||
            _bitmapWidth != image.PixelWidth ||
            _bitmapHeight != image.PixelHeight)
        {
            LoadImage(image);
        }

        if (_visible && _imageUploaded)
        {
            if (screenX == _lastX && screenY == _lastY)
                return true;

            if (NativeMethods.SetWindowPos(_handle, nint.Zero, screenX, screenY, 0, 0,
                NativeMethods.SwpNoSize | NativeMethods.SwpNoActivate | NativeMethods.SwpNoZOrder))
            {
                _lastX = screenX;
                _lastY = screenY;
                return true;
            }
        }

        NativeMethods.Win32Point destination = new()
        {
            X = screenX,
            Y = screenY
        };
        NativeMethods.Win32Point source = default;
        NativeMethods.Win32Size size = new()
        {
            Width = _bitmapWidth,
            Height = _bitmapHeight
        };
        NativeMethods.BlendFunction blend = new()
        {
            Operation = AcSrcOver,
            SourceConstantAlpha = byte.MaxValue,
            AlphaFormat = AcSrcAlpha
        };
        nint screenDeviceContext = NativeMethods.GetDC(nint.Zero);
        try
        {
            if (!NativeMethods.UpdateLayeredWindow(
                    _handle,
                    screenDeviceContext,
                    in destination,
                    in size,
                    _memoryDeviceContext,
                    in source,
                    0,
                    in blend,
                    UlwAlpha))
            {
                return false;
            }
        }
        finally
        {
            if (screenDeviceContext != nint.Zero)
            {
                NativeMethods.ReleaseDC(
                    nint.Zero,
                    screenDeviceContext);
            }
        }

        _lastX = screenX;
        _lastY = screenY;
        _imageUploaded = true;
        if (!_visible)
        {
            NativeMethods.ShowWindow(_handle, SwShowNoActivate);
            _visible = true;
        }
        return true;
    }

    private void LoadImage(BitmapSource image)
    {
        BitmapSource converted = image.Format == PixelFormats.Pbgra32
            ? image
            : new FormatConvertedBitmap(
                image,
                PixelFormats.Pbgra32,
                null,
                0);
        int width = converted.PixelWidth;
        int height = converted.PixelHeight;
        int stride = checked(width * 4);
        int byteCount = checked(stride * height);

        NativeMethods.BitmapInfo bitmapInfo = new()
        {
            Header = new NativeMethods.BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<NativeMethods.BitmapInfoHeader>(),
                Width = width,
                Height = -height,
                Planes = 1,
                BitCount = 32
            }
        };
        nint newBitmap = NativeMethods.CreateDIBSection(
            _memoryDeviceContext,
            in bitmapInfo,
            DibRgbColours,
            out nint bits,
            nint.Zero,
            0);
        if (newBitmap == nint.Zero || bits == nint.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        try
        {
            converted.CopyPixels(new Int32Rect(0, 0, width, height), bits, byteCount, stride);
        }
        catch
        {
            NativeMethods.DeleteObject(newBitmap);
            throw;
        }
        nint replacedBitmap =
            NativeMethods.SelectObject(
                _memoryDeviceContext,
                newBitmap);
        if (_bitmap == nint.Zero)
            _previousBitmap = replacedBitmap;
        else
            NativeMethods.DeleteObject(_bitmap);

        _imageUploaded = false;
        _bitmap = newBitmap;
        _loadedImage = image;
        _bitmapWidth = width;
        _bitmapHeight = height;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        if (_handle != nint.Zero)
        {
            NativeMethods.ShowWindow(_handle, SwHide);
            NativeMethods.DestroyWindow(_handle);
            _handle = nint.Zero;
        }

        if (_memoryDeviceContext != nint.Zero)
        {
            if (_bitmap != nint.Zero)
            {
                NativeMethods.SelectObject(
                    _memoryDeviceContext,
                    _previousBitmap);
                NativeMethods.DeleteObject(_bitmap);
                _bitmap = nint.Zero;
            }

            NativeMethods.DeleteDC(_memoryDeviceContext);
            _memoryDeviceContext = nint.Zero;
        }
    }
}
