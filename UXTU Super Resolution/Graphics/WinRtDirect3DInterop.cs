using System.Runtime.InteropServices;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.DirectX.Direct3D11;
using WinRtDirect3DDevice = Windows.Graphics.DirectX.Direct3D11.IDirect3DDevice;

namespace Universal_x86_Tuning_Utility.SuperResolution.Graphics;

internal static class WinRtDirect3DInterop
{
    private static readonly Guid Direct3DDxgiInterfaceAccessIid =
        new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    public static WinRtDirect3DDevice CreateCaptureDevice(ID3D11Device device)
    {
        using IDXGIDevice dxgiDevice = device.QueryInterface<IDXGIDevice>();
        int hResult = CreateDirect3D11DeviceFromDxgiDevice(
            dxgiDevice.NativePointer,
            out nint abiDevice);
        Marshal.ThrowExceptionForHR(hResult);

        try
        {
            return WinRT.MarshalInterface<WinRtDirect3DDevice>.FromAbi(abiDevice);
        }
        finally
        {
            WinRT.MarshalInterface<WinRtDirect3DDevice>.DisposeAbi(abiDevice);
        }
    }

    private static readonly Guid TextureIid = typeof(ID3D11Texture2D).GUID;

    public static unsafe ID3D11Texture2D GetTexture(IDirect3DSurface surface)
    {
        var projection = surface as WinRT.IWinRTObject;
        nint inspectable = projection is null
            ? WinRT.MarshalInterface<IDirect3DSurface>.FromManaged(surface)
            : projection.NativeObject.ThisPtr;

        try
        {
            Guid interfaceId = Direct3DDxgiInterfaceAccessIid;
            int hResult = Marshal.QueryInterface(inspectable, in interfaceId, out nint accessPointer);
            Marshal.ThrowExceptionForHR(hResult);

            try
            {
                Guid textureId = TextureIid;
                nint texture = 0;
                var getInterface = (delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(nint**)accessPointer)[3];
                Marshal.ThrowExceptionForHR(getInterface(accessPointer, &textureId, &texture));
                return new ID3D11Texture2D(texture);
            }
            finally
            {
                Marshal.Release(accessPointer);
            }
        }
        finally
        {
            if (projection is null)
                WinRT.MarshalInterface<IDirect3DSurface>.DisposeAbi(inspectable);
            else
                GC.KeepAlive(projection);
        }
    }

    [DllImport(
        "d3d11.dll",
        EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice",
        ExactSpelling = true)]
    private static extern int CreateDirect3D11DeviceFromDxgiDevice(
        nint dxgiDevice,
        out nint graphicsDevice);
}
