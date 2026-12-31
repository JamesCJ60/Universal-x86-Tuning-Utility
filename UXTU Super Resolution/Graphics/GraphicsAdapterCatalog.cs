using Universal_x86_Tuning_Utility.SuperResolution.Models;
using Vortice.Direct3D;
using Vortice.Direct3D12;
using Vortice.DXGI;
using static Vortice.Direct3D12.D3D12;
using static Vortice.DXGI.DXGI;

namespace Universal_x86_Tuning_Utility.SuperResolution.Graphics;

public static class GraphicsAdapterCatalog
{
    private const uint NvidiaVendorId = 0x10DE;

    public static IReadOnlyList<GraphicsAdapterOption> GetAvailableAdapters()
    {
        List<GraphicsAdapterOption> adapters = [GraphicsAdapterOption.Automatic];

        using IDXGIFactory4 factory = CreateDXGIFactory1<IDXGIFactory4>();
        foreach (IDXGIAdapter1 adapter in EnumerateHardwareAdapters(factory))
        {
            using (adapter)
            {
                AdapterDescription1 description = adapter.Description1;
                if (D3D12CreateDevice(
                        adapter,
                        FeatureLevel.Level_11_0,
                        out ID3D12Device? probeDevice).Failure ||
                    probeDevice is null)
                {
                    continue;
                }

                probeDevice.Dispose();
                adapters.Add(new GraphicsAdapterOption(description.Luid, description.Description.TrimEnd('\0')));
            }
        }

        return adapters;
    }


    public static bool SupportsVariableRateShading(
        GraphicsAdapterOption selection)
    {
        try
        {
            using IDXGIFactory4 factory =
                CreateDXGIFactory1<IDXGIFactory4>();
            using IDXGIAdapter1 adapter = OpenAdapter(factory, selection);
            if (D3D12CreateDevice(
                    adapter,
                    FeatureLevel.Level_11_0,
                    out ID3D12Device? device).Failure ||
                device is null)
            {
                return false;
            }

            using (device)
            {
                return device.Options6.VariableShadingRateTier !=
                    VariableShadingRateTier.NotSupported;
            }
        }
        catch
        {
            return false;
        }
    }

    internal static IDXGIAdapter1 OpenAdapter(
        IDXGIFactory4 factory,
        GraphicsAdapterOption selection)
    {
        if (selection.AdapterLuid is { } luid)
        {
            var result = factory.EnumAdapterByLuid(luid, out IDXGIAdapter1? selected);
            if (result.Success && selected is not null)
                return selected;

            throw new InvalidOperationException(
                "The selected graphics adapter is no longer available. Choose another GPU and try again.");
        }

        IDXGIAdapter1? fallback = null;
        try
        {
            foreach (IDXGIAdapter1 adapter in EnumerateHardwareAdapters(factory, GpuPreference.MinimumPower))
            {
                bool keep = false;
                try
                {
                    bool nvidia = adapter.Description1.VendorId == NvidiaVendorId;
                    if (nvidia && fallback is not null)
                        continue;

                    var result = D3D12CreateDevice(adapter, FeatureLevel.Level_11_0, out ID3D12Device? probe);
                    probe?.Dispose();
                    if (result.Failure || probe is null)
                        continue;

                    keep = true;
                    if (!nvidia)
                        return adapter;
                    fallback = adapter;
                }
                finally
                {
                    if (!keep)
                        adapter.Dispose();
                }
            }

            if (fallback is not null)
            {
                IDXGIAdapter1 chosen = fallback;
                fallback = null;
                return chosen;
            }
        }
        finally
        {
            fallback?.Dispose();
        }
        throw new PlatformNotSupportedException(
            "No hardware graphics adapter with Direct3D 12 feature level 11_0 support was found.");
    }

    private static IEnumerable<IDXGIAdapter1> EnumerateHardwareAdapters(
        IDXGIFactory4 factory,
        GpuPreference preference = GpuPreference.HighPerformance)
    {
        using IDXGIFactory6? factory6 = factory.QueryInterfaceOrNull<IDXGIFactory6>();
        if (factory6 is not null)
        {
            for (uint index = 0;
                 factory6.EnumAdapterByGpuPreference(
                     index,
                     preference,
                     out IDXGIAdapter1? adapter).Success;
                 index++)
            {
                if (adapter is null)
                    continue;

                if ((adapter.Description1.Flags & AdapterFlags.Software) != AdapterFlags.None)
                {
                    adapter.Dispose();
                    continue;
                }

                yield return adapter;
            }

            yield break;
        }

        for (uint index = 0;
             factory.EnumAdapters1(index, out IDXGIAdapter1? adapter).Success;
             index++)
        {
            if (adapter is null)
                continue;

            if ((adapter.Description1.Flags & AdapterFlags.Software) != AdapterFlags.None)
            {
                adapter.Dispose();
                continue;
            }

            yield return adapter;
        }
    }
}
