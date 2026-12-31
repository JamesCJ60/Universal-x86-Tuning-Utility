using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Universal_x86_Tuning_Utility.Scripts.Misc;

namespace Universal_x86_Tuning_Utility.Services;

internal static partial class GameBarSystem
{
    private sealed record MonitorSettings(string Key, long Time, GameBarControl? Brightness, GameBarControl? Refresh);
    private static MonitorSettings? _monitor;

    private static MonitorSettings DisplayControls(string? id, int value)
    {
        var window = GetForegroundWindow();
        var screen = Screen.FromHandle(window);
        var name = screen.DeviceName.TrimEnd('\0');
        var device = new Display.DISPLAY_DEVICE { cb = (uint)Marshal.SizeOf<Display.DISPLAY_DEVICE>() };
        const uint interfaceName = 1;
        var instance = Display.EnumDisplayDevices(name, 0, ref device, interfaceName) ? device.DeviceID : "";
        var key = HashCode.Combine(name, instance, screen.Bounds).ToString("X8", CultureInfo.InvariantCulture);
        var cached = _monitor;
        if (id == null || cached?.Key != key || Environment.TickCount64 - cached.Time > 3000) cached = null;

        var brightnessId = "brightness:" + key;
        var refreshId = "refresh:" + key;
        var brightness = cached?.Brightness;
        var refresh = cached?.Refresh;
        if (cached == null || id == brightnessId)
        {
            int? level = id == brightnessId ? value : null;
            var result = PanelBrightness(instance, level) ?? MonitorBrightness(window, level);
            brightness = result.HasValue ? new(brightnessId, "Brightness", "Slider", Number(result.Value), Max: 100, Unit: "%") : null;
        }
        if (cached == null || id == refreshId)
            refresh = RefreshRate(name, refreshId, id == refreshId ? value : null);
        return _monitor = new(key, cached?.Time ?? Environment.TickCount64, brightness, refresh);
    }

    private static GameBarControl? RefreshRate(string name, string id, int? requested)
    {
        var current = new Display.DEVMODE { dmSize = (short)Marshal.SizeOf<Display.DEVMODE>() };
        if (!Display.EnumDisplaySettings(name, Display.ENUM_CURRENT_SETTINGS, ref current) || current.dmDisplayFrequency <= 1)
            return null;

        var rates = new SortedSet<int> { current.dmDisplayFrequency };
        var mode = new Display.DEVMODE { dmSize = current.dmSize };
        for (uint index = 0; Display.EnumDisplaySettings(name, index, ref mode); index++)
        {
            if (mode.dmPelsWidth == current.dmPelsWidth && mode.dmPelsHeight == current.dmPelsHeight &&
                mode.dmBitsPerPel == current.dmBitsPerPel && mode.dmDisplayOrientation == current.dmDisplayOrientation &&
                mode.dmDisplayFlags == current.dmDisplayFlags && mode.dmDisplayFrequency > 1)
                rates.Add(mode.dmDisplayFrequency);
        }
        if (rates.Count < 2) return null;
        if (requested is int rate && rate != current.dmDisplayFrequency)
        {
            if (!rates.Contains(rate)) return null;
            current.dmFields = (int)(Display.DisplaySettingsFlags.DM_PELSWIDTH | Display.DisplaySettingsFlags.DM_PELSHEIGHT |
                Display.DisplaySettingsFlags.DM_DISPLAYFREQUENCY);
            current.dmDisplayFrequency = rate;
            if (Display.ChangeDisplaySettingsEx(name, ref current, IntPtr.Zero, (uint)Display.ChangeDisplaySettingsFlags.CDS_TEST, IntPtr.Zero) != 0 ||
                Display.ChangeDisplaySettingsEx(name, ref current, IntPtr.Zero, (uint)Display.ChangeDisplaySettingsFlags.CDS_UPDATEREGISTRY, IntPtr.Zero) != 0 ||
                !Display.EnumDisplaySettings(name, Display.ENUM_CURRENT_SETTINGS, ref current) || current.dmDisplayFrequency != rate) return null;
        }
        var choices = rates.Select(rate => new GameBarChoice(Number(rate), Number(rate) + " Hz")).ToList();
        return new(id, "Display Refresh Rate", "Choice", Number(current.dmDisplayFrequency), Choices: choices);
    }

    private static int? PanelBrightness(string instance, int? requested)
    {
        try
        {
            using var search = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightness WHERE Active = TRUE");
            using var monitors = search.Get();
            foreach (ManagementObject panel in monitors)
            {
                using (panel)
                {
                    if (panel["InstanceName"] is not string name || panel["CurrentBrightness"] is not byte current || current > 100)
                        continue;
                    var suffix = name.LastIndexOf('_');
                    var path = (suffix > 0 ? name[..suffix] : name).Replace('\\', '#');
                    if (!instance.Contains(path, StringComparison.OrdinalIgnoreCase) && Screen.AllScreens.Length != 1) continue;
                    if (requested == null) return current;
                    var level = (byte)requested.Value;
                    if (panel["Level"] is byte[] { Length: > 0 } levels)
                        level = levels.MinBy(step => Math.Abs(step - requested.Value));
                    if (level == current) return current;
                    if (level > 100) return null;
                    var method = panel.Path.Path.Replace("WmiMonitorBrightness.", "WmiMonitorBrightnessMethods.", StringComparison.OrdinalIgnoreCase);
                    using var target = new ManagementObject(method);
                    var status = target.InvokeMethod("WmiSetBrightness", new object[] { 0u, level });
                    return status is 0u ? level : null;
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
        {
        }
        return null;
    }

    private static int? MonitorBrightness(IntPtr window, int? requested)
    {
        const uint nearest = 2;
        var display = MonitorFromWindow(window, nearest);
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(display, out var count) || count != 1 ||
            !GetPhysicalMonitorsFromHMONITOR(display, count, out var monitor)) return null;
        try
        {
            const uint brightness = 2;
            if (!GetMonitorCapabilities(monitor.Handle, out var capabilities, out _) || (capabilities & brightness) == 0 ||
                !GetMonitorBrightness(monitor.Handle, out var min, out var current, out var max) ||
                max <= min || current < min || current > max) return null;
            if (requested.HasValue)
            {
                var target = min + (uint)Math.Round(requested.Value * (max - min) / 100d);
                if (target != current && !SetMonitorBrightness(monitor.Handle, target)) return null;
                current = target;
            }
            return (int)Math.Round((current - min) * 100d / (max - min));
        }
        finally
        {
            DestroyPhysicalMonitor(monitor.Handle);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [DllImport("dxva2.dll")]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr display, out uint count);

    [DllImport("dxva2.dll")]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr display, uint count, out PhysicalMonitor monitor);

    [DllImport("dxva2.dll")]
    private static extern bool GetMonitorCapabilities(IntPtr monitor, out uint capabilities, out uint temperatures);

    [DllImport("dxva2.dll")]
    private static extern bool GetMonitorBrightness(IntPtr monitor, out uint min, out uint current, out uint max);

    [DllImport("dxva2.dll")]
    private static extern bool SetMonitorBrightness(IntPtr monitor, uint brightness);

    [DllImport("dxva2.dll")]
    private static extern bool DestroyPhysicalMonitor(IntPtr monitor);
}
