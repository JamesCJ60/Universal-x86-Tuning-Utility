using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using System;
using System.Runtime.InteropServices;

namespace Universal_x86_Tuning_Utility.Services
{
    public static class PawnIoDetectionService
    {
        private static readonly string OldDevicePath = @"\\.\PawnIO";
        private static readonly string DevicePath = @"\\?\GLOBALROOT\Device\PawnIO";

        private const uint GenericReadWrite = 0xC0000000;
        private const uint FILE_SHARE_READ = 0x00000001;
        private const uint FILE_SHARE_WRITE = 0x00000002;
        private const uint OPEN_EXISTING = 3;

        private const int ERROR_FILE_NOT_FOUND = 2;
        private const int ERROR_PATH_NOT_FOUND = 3;
        private const int ERROR_ACCESS_DENIED = 5;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFile(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        public static bool IsInstalled() => GetStatus() is PawnIoDetectionResult.Available
            or PawnIoDetectionResult.AccessDenied or PawnIoDetectionResult.InstalledUnavailable;

        public static PawnIoDetectionResult GetStatus()
        {
            var current = CheckDevicePath(DevicePath);
            if (current == PawnIoDetectionResult.Available) return current;

            var legacy = CheckDevicePath(OldDevicePath);
            if (legacy == PawnIoDetectionResult.Available) return legacy;
            if (current == PawnIoDetectionResult.AccessDenied || legacy == PawnIoDetectionResult.AccessDenied)
                return PawnIoDetectionResult.AccessDenied;

            try
            {
                using var service = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
                if (service?.GetValue("Type") is 1 && service.GetValue("ImagePath") is string path &&
                    !string.IsNullOrWhiteSpace(path))
                    return PawnIoDetectionResult.InstalledUnavailable;
            }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Serilog.Log.Warning(error, "Unable to check the PawnIO driver registration");
                return PawnIoDetectionResult.UnknownError;
            }

            return current == PawnIoDetectionResult.NotFound && legacy == PawnIoDetectionResult.NotFound
                ? PawnIoDetectionResult.NotFound
                : PawnIoDetectionResult.UnknownError;
        }

        public static bool ShouldOpenInstaller()
        {
            var status = GetStatus();
            if (status != PawnIoDetectionResult.Available)
                Serilog.Log.Warning("PawnIO device status at startup: {Status}", status);

            return status == PawnIoDetectionResult.NotFound;
        }

        private static PawnIoDetectionResult CheckDevicePath(string path)
        {
            using SafeFileHandle handle = CreateFile(
                path,
                GenericReadWrite,
                FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (!handle.IsInvalid)
                return PawnIoDetectionResult.Available;

            int errorCode = Marshal.GetLastWin32Error();

            return errorCode switch
            {
                ERROR_FILE_NOT_FOUND => PawnIoDetectionResult.NotFound,
                ERROR_PATH_NOT_FOUND => PawnIoDetectionResult.NotFound,

                ERROR_ACCESS_DENIED => PawnIoDetectionResult.AccessDenied,

                _ => PawnIoDetectionResult.UnknownError
            };
        }
    }

    public enum PawnIoDetectionResult
    {
        Available,
        AccessDenied,
        NotFound,
        UnknownError,
        InstalledUnavailable
    }
}