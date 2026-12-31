using System.Diagnostics;
using System.Text;
using Universal_x86_Tuning_Utility.SuperResolution.Interop;
using Universal_x86_Tuning_Utility.SuperResolution.Models;

namespace Universal_x86_Tuning_Utility.SuperResolution.Services;

public sealed class WindowCatalog
{
    public static nint GetForegroundRoot(out bool ownedByHost)
    {
        nint root = NativeMethods.GetAncestor(NativeMethods.GetForegroundWindow(), NativeMethods.GaRoot);
        NativeMethods.GetWindowThreadProcessId(root, out uint processId);
        ownedByHost = processId == Environment.ProcessId;
        return root;
    }

    public IReadOnlyList<WindowTarget> GetCapturableWindows()
    {
        List<WindowTarget> windows = [];
        nint shellWindow = NativeMethods.GetShellWindow();
        int currentProcessId = Environment.ProcessId;

        NativeMethods.EnumWindows((window, _) =>
        {
            if (window == shellWindow ||
                !NativeMethods.IsWindowVisible(window) ||
                NativeMethods.IsIconic(window) ||
                NativeMethods.GetAncestor(window, NativeMethods.GaRoot) != window)
            {
                return true;
            }

            int titleLength = NativeMethods.GetWindowTextLength(window);
            if (titleLength <= 0)
                return true;

            NativeMethods.GetWindowThreadProcessId(window, out uint rawProcessId);
            int processId = unchecked((int)rawProcessId);
            if (processId <= 0 || processId == currentProcessId)
                return true;

            StringBuilder title = new(titleLength + 1);
            if (NativeMethods.GetWindowText(window, title, title.Capacity) <= 0)
                return true;

            try
            {
                using Process process = Process.GetProcessById(processId);
                if (!process.HasExited)
                {
                    windows.Add(new WindowTarget(
                        window,
                        processId,
                        process.ProcessName,
                        title.ToString()));
                }
            }
            catch
            {
            }

            return true;
        }, nint.Zero);

        return windows
            .OrderBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(window => window.ProcessName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public MonitorDescriptor GetMonitor(nint window)
    {
        nint handle = NativeMethods.MonitorFromWindow(window, NativeMethods.MonitorDefaultToNearest);
        if (handle == nint.Zero)
            throw new InvalidOperationException("Windows could not determine the display for the selected window.");

        NativeMethods.MonitorInfoEx info = NativeMethods.MonitorInfoEx.Create();
        if (!NativeMethods.GetMonitorInfo(handle, ref info))
            throw new InvalidOperationException("Windows could not read the selected display geometry.");

        return new MonitorDescriptor(
            handle,
            ToNativeRect(info.Monitor),
            ToNativeRect(info.WorkArea),
            info.DeviceName,
            GetRefreshRate(info.DeviceName));
    }

    private static int GetRefreshRate(string deviceName)
    {
        nint deviceContext = NativeMethods.CreateDC(
            "DISPLAY",
            deviceName,
            null,
            nint.Zero);
        if (deviceContext == nint.Zero)
            return 60;

        try
        {
            int refreshRate = NativeMethods.GetDeviceCaps(
                deviceContext,
                NativeMethods.VerticalRefresh);
            return refreshRate > 1
                ? refreshRate
                : 60;
        }
        finally
        {
            NativeMethods.DeleteDC(deviceContext);
        }
    }

    public nint FindCurrentHandle(WindowTarget target)
    {
        if (IsCapturableProcessWindow(target.Handle, target.ProcessId))
            return target.Handle;

        IReadOnlyList<WindowTarget> candidates = GetCapturableWindows()
            .Where(candidate => candidate.ProcessId == target.ProcessId)
            .ToArray();

        return candidates
            .FirstOrDefault(candidate =>
                string.Equals(candidate.Title, target.Title, StringComparison.Ordinal))
            ?.Handle
            ?? candidates.FirstOrDefault()?.Handle
            ?? nint.Zero;
    }

    public WindowTarget? FindCapturableWindow(nint window)
    {
        if (window == nint.Zero)
            return null;

        nint root = NativeMethods.GetAncestor(
            window,
            NativeMethods.GaRoot);
        return GetCapturableWindows()
            .FirstOrDefault(candidate =>
                candidate.Handle == root);
    }

    private static bool IsCapturableProcessWindow(nint window, int processId)
    {
        if (!NativeMethods.IsWindow(window) ||
            !NativeMethods.IsWindowVisible(window) ||
            NativeMethods.IsIconic(window) ||
            NativeMethods.GetAncestor(window, NativeMethods.GaRoot) != window)
        {
            return false;
        }

        NativeMethods.GetWindowThreadProcessId(window, out uint rawProcessId);
        return unchecked((int)rawProcessId) == processId;
    }

    private static NativeRect ToNativeRect(NativeMethods.Win32Rect value) =>
        new(value.Left, value.Top, value.Right, value.Bottom);
}
