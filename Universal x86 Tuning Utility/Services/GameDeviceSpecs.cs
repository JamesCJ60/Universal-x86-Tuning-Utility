using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Universal_x86_Tuning_Utility.Scripts;
using Universal_x86_Tuning_Utility.Scripts.ASUS;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace Universal_x86_Tuning_Utility.Services;

internal static class GameMemory
{
    private static readonly Regex Amount = new(
        @"(?<![\d.,])(?<value>\d{1,3}(?:[, .]\d{3})|\d{1,6}(?:[.,]\d{1,2})?)\s*-?\s*" +
        @"(?<unit>[gm]i?[bo]|(?:giga|mega)bytes?|[гм]і?б(?:айт)?|(?:мега|г[иі]га)байт|[جم]ي[جغ]ابايت)(?=v?ram|(?![a-z]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static double? Gigabytes(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = Amount.Match(text.Replace('\u00a0', ' ').Replace('\u202f', ' ').Replace('\u066b', '.').Replace('\u066c', ','));
        if (!match.Success) return null;
        var number = match.Groups["value"].Value.Replace(',', '.').Replace(' ', '.');
        if (number.Length > 4 && number[^4] == '.') number = number.Remove(number.Length - 4, 1);
        if (!char.IsAsciiDigit(number[0]))
            number = Regex.Replace(number, @"\d", digit => CharUnicodeInfo.GetDecimalDigitValue(digit.Value[0]).ToString(CultureInfo.InvariantCulture));
        if (!double.TryParse(number, NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out double amount) || amount <= 0) return null;
        return match.Groups["unit"].Value.ToLowerInvariant()[0] is 'm' or 'м' or 'م' ? amount / 1024 : amount;
    }
}

internal readonly record struct Direct3D12Features(bool Supported, ShaderModel ShaderModel, bool? RayTracing);

internal sealed record GameDeviceSpecs(string Cpu, string Gpu, double? RamGb, double? VramGb)
{
    private static readonly Dictionary<Vortice.Luid, FeatureLevel> FeatureLevels = new();
    private static readonly Dictionary<Vortice.Luid, Direct3D12Features> Features = new();
    internal FeatureLevel? GraphicsLevel { get; init; }
    internal Direct3D12Features? Direct3D12 { get; init; }
    internal double? SharedMemoryGb { get; init; }
    internal bool? IsIntegrated { get; init; } = GameGpuPerformance.IsIntegrated(Gpu);

    internal double? GraphicsMemory(double? requiredRam)
    {
        if (IsIntegrated != true) return VramGb;
        var shared = SharedMemoryGb ?? RamGb / 2;
        if (shared == null) return VramGb;
        var capacity = shared.Value + (VramGb ?? 0);
        return RamGb is double ram ? Math.Min(capacity, Math.Max(0, ram - (requiredRam ?? 0))) : capacity;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetPhysicallyInstalledSystemMemory(out ulong kilobytes);

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong Physical;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    private static double? GetRam()
    {
        if (GetPhysicallyInstalledSystemMemory(out var kb) && kb > 0) return kb / (1024d * 1024);
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status) || status.Physical == 0) return null;
        var gb = status.Physical / (1024d * 1024 * 1024);
        return Math.Ceiling(gb) % 2 == 0 && Math.Ceiling(gb) - gb <= 0.25 ? Math.Ceiling(gb) : gb;
    }

    internal static bool IntegratedOnly()
    {
        try
        {
            return App.wmi?.DeviceGet(ASUSWmi.GPUEco) == 1;
        }
        catch (Exception error)
        {
            Serilog.Log.Debug(error, "Could not read the graphics mode");
            return false;
        }
    }

    private static bool? IsDedicated(IDXGIAdapter1 adapter, uint vendor, string name)
    {
        if (GameGpuPerformance.IsIntegrated(name)) return false;
        if (vendor == 0x10DE || GameGpuPerformance.HasDedicatedMemory(name)) return true;
        try
        {
            using var details = adapter.QueryInterfaceOrNull<IDXGIAdapter3>();
            return details == null ? null : details.QueryVideoMemoryInfo(0, MemorySegmentGroup.NonLocal).Budget > 0;
        }
        catch (SharpGen.Runtime.SharpGenException)
        {
            return null;
        }
    }

    private static FeatureLevel? ReadGraphicsLevel(IDXGIAdapter1 adapter, Vortice.Luid id)
    {
        lock (FeatureLevels)
        {
            if (FeatureLevels.TryGetValue(id, out var level)) return level;
            try
            {
                level = D3D11.GetSupportedFeatureLevel(adapter);
                if (level < FeatureLevel.Level_9_1) return null;
                FeatureLevels[id] = level;
                return level;
            }
            catch (SharpGen.Runtime.SharpGenException) { return null; }
        }
    }

    private static Direct3D12Features? ReadDirect3D12(IDXGIAdapter1 adapter, Vortice.Luid id)
    {
        lock (Features)
        {
            if (Features.TryGetValue(id, out var features)) return features;
            try
            {
                var result = D3D12.D3D12CreateDevice<ID3D12Device>(adapter, FeatureLevel.Level_11_0, out var device);
                if (result == Vortice.DXGI.ResultCode.Unsupported) return Features[id] = new(false, default, false);
                if (result.Failure || device == null) return null;
                using (device)
                {
                    var options = new FeatureDataD3D12Options5();
                    bool? tracing = device.CheckFeatureSupport(Vortice.Direct3D12.Feature.Options5, ref options)
                        ? options.RaytracingTier != RaytracingTier.NotSupported : null;
                    return Features[id] = new(true, device.CheckHighestShaderModel(ShaderModel.Model6_9), tracing);
                }
            }
            catch (SharpGen.Runtime.SharpGenException) { return null; }
        }
    }

    private static IEnumerable<GameDeviceSpecs> Adapters(string cpu, double? ram, bool integratedOnly,
        bool checkGraphicsLevel, bool checkDirect3D12)
    {
        const double gigabyte = 1024d * 1024 * 1024;
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory6>();
        for (uint index = 0; factory.EnumAdapterByGpuPreference(index, GpuPreference.HighPerformance, out IDXGIAdapter1? adapter).Success; index++)
        {
            if (adapter == null) continue;
            using (adapter)
            {
                AdapterDescription1 info;
                try { info = adapter.Description1; }
                catch (SharpGen.Runtime.SharpGenException) { continue; }
                if ((info.Flags & (AdapterFlags.Software | AdapterFlags.Remote)) != 0) continue;
                var gpu = GameGpuPerformance.ResolveAdapter(info.Description.TrimEnd('\0', ' '), cpu);
                var gb = (ulong)info.DedicatedVideoMemory / gigabyte;
                var dedicated = IsDedicated(adapter, info.VendorId, gpu);
                if (integratedOnly && dedicated != false) continue;
                var shared = dedicated == false ? (ulong)info.SharedSystemMemory / gigabyte : 0;
                double? local = dedicated == false ? gb + (ulong)info.DedicatedSystemMemory / gigabyte
                    : gb > 0 ? Math.Round(gb, 1) : null;
                yield return new(cpu, gpu, ram, local)
                {
                    IsIntegrated = !dedicated,
                    Direct3D12 = checkDirect3D12 ? ReadDirect3D12(adapter, info.Luid) : null,
                    GraphicsLevel = checkGraphicsLevel ? ReadGraphicsLevel(adapter, info.Luid) : null,
                    SharedMemoryGb = shared > 0 ? shared : null
                };
            }
        }
    }

    private static GameDeviceSpecs? PreferredAdapter(IEnumerable<GameDeviceSpecs> adapters, bool integratedOnly)
    {
        GameDeviceSpecs? fallback = null;
        foreach (var adapter in adapters)
        {
            if (adapter.IsIntegrated == integratedOnly) return adapter;
            if (!integratedOnly) fallback ??= adapter;
        }
        return fallback;
    }

    internal static GameDeviceSpecs Read(bool checkGraphicsLevel = false, bool checkDirect3D12 = false)
    {
        string cpu = Family.CPUName;
        if (string.IsNullOrWhiteSpace(cpu))
            cpu = Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null)?.ToString()?.Trim() ?? "";

        var ram = GetRam();
        try
        {
            var integratedOnly = IntegratedOnly();
            var device = PreferredAdapter(Adapters(cpu, ram, integratedOnly, checkGraphicsLevel, checkDirect3D12), integratedOnly);
            if (device != null) return device;
        }
        catch (Exception error)
        {
            Serilog.Log.Debug(error, "Could not read the graphics adapters");
        }
        return new(cpu, "", ram, null);
    }
}
