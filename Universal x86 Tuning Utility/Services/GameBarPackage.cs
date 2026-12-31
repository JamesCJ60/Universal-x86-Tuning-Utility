using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Management.Deployment;
using static Universal_x86_Tuning_Utility.Services.LocalizationService;

namespace Universal_x86_Tuning_Utility.Services;

internal static class GameBarPackage
{
    internal const string Identity = "JamesCJ60.UXTUGamebar";
    private const string PublisherId = "xpn6hqrjfq0mp";
    internal const string Family = Identity + "_" + PublisherId;
    private const string LocationKey = @"Software\JamesCJ60\UXTU";
    private const string DirectoryValue = "GameBarDirectory";
    private const string Framework = "Microsoft.VCLibs.140.00_8wekyb3d8bbwe";
    private const string WinUI = "Microsoft.UI.Xaml.2.8_8wekyb3d8bbwe";
    private static readonly Version MinimumFramework = new(14, 0, 30704, 0);
    private static readonly Version MinimumWinUI = new(8, 2208, 12001, 0);

    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int info, out IntPtr value, out int size);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr value);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, [Out] IntPtr[]? names,
        ref uint length, IntPtr buffer);

    private static (string Name, Version Version)? Find(string family = Family)
    {
        uint count = 0, length = 0;
        int result = GetPackagesByPackageFamily(family, ref count, null, ref length, IntPtr.Zero);
        if (result == 0 && count == 0) return null;
        if (result != 122) throw new Win32Exception(result);

        var names = new IntPtr[count];
        var buffer = Marshal.AllocHGlobal(checked((int)length * sizeof(char)));
        try
        {
            result = GetPackagesByPackageFamily(family, ref count, names, ref length, buffer);
            if (result != 0) throw new Win32Exception(result);
            (string Name, Version Version)? latest = null;
            for (int i = 0; i < count; i++)
            {
                var name = Marshal.PtrToStringUni(names[i]);
                if (name == null) continue;
                var parts = name.Split('_');
                if (parts.Length == 5 && parts[2] == "x64" && parts[3].Length == 0 &&
                    parts[0] + "_" + parts[4] == family && Version.TryParse(parts[1], out var version) &&
                    (latest == null || version > latest.Value.Version))
                    latest = (name, version);
            }
            return latest;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static void UpdateLocation(bool? installed = null)
    {
        try
        {
            if (installed == null && Find() == null) return;
            if (installed == false)
            {
                using var previous = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(LocationKey, true);
                previous?.DeleteValue(DirectoryValue, false);
                return;
            }

            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(LocationKey);
            if (!string.Equals(key.GetValue(DirectoryValue) as string, AppContext.BaseDirectory, StringComparison.OrdinalIgnoreCase))
                key.SetValue(DirectoryValue, AppContext.BaseDirectory);
        }
        catch (Exception error)
        {
            Serilog.Log.Debug(error, "Could not update the UXTU location for Game Bar");
        }
    }

    internal static Task<(Version? Installed, Version? Bundled, bool Cleanup)> StatusAsync() => Task.Run(() =>
    {
        var current = Find()?.Version;
        var bundled = GameBarBundle.IsAvailable ? GameBarBundle.ReadVersion() : null;
        return (current, bundled, current == null && GameBarCertificates.NeedsCleanup());
    });

    private static string SessionInfo(int info)
    {
        if (!WTSQuerySessionInformation(IntPtr.Zero, -1, info, out var value, out _)) throw new Win32Exception();
        try { return Marshal.PtrToStringUni(value) ?? string.Empty; }
        finally { WTSFreeMemory(value); }
    }

    private static void CheckAccount()
    {
        const int userName = 5;
        const int domainName = 7;
        using var current = WindowsIdentity.GetCurrent();
        var desktop = new NTAccount(SessionInfo(domainName), SessionInfo(userName));
        if (!string.Equals(current.Name, desktop.Value, StringComparison.OrdinalIgnoreCase) &&
            !desktop.Translate(typeof(SecurityIdentifier)).Equals(current.User))
            throw new InvalidOperationException(Get("Close UXTU and reopen it using your own Windows account."));
    }

    internal static Task ChangeAsync(bool install) => Task.Run(async () =>
    {
        CheckAccount();
        using var gate = new Semaphore(1, 1, @"Global\UXTU.Gamebar.Deployment");
        if (!gate.WaitOne(0))
            throw new InvalidOperationException(Get("The widget is already being updated. Try again shortly."));
        try
        {
            var manager = new PackageManager();
            await DeployAsync(manager, install);
            UpdateLocation(install);
            GameBarCertificates.RemoveUnused(manager, Find()?.Name);
        }
        finally
        {
            gate.Release();
        }
    });

    private static async Task DeployAsync(PackageManager manager, bool install)
    {
        var current = Find();
        if (!install)
        {
            if (current == null) return;
            await CompleteAsync(manager.RemovePackageAsync(current.Value.Name), null);
            if (Find() != null) throw new InvalidOperationException(Get("This setting is unavailable."));
            return;
        }

        var version = GameBarBundle.ReadVersion();
        if (current?.Version >= version) return;
        using var widget = new GameBarBundle(GameBarBundle.Widget);
        using var signer = widget.VerifySigner();
        using var framework = Find(Framework)?.Version >= MinimumFramework ? null : new GameBarBundle(GameBarBundle.Framework);
        using var winUI = Find(WinUI)?.Version >= MinimumWinUI ? null : new GameBarBundle(GameBarBundle.WinUI);
        var dependencies = new List<Uri>(2);
        if (framework != null) dependencies.Add(framework.Uri);
        if (winUI != null) dependencies.Add(winUI.Uri);
        var name = $"{Identity}_{version}_x64__{PublisherId}";
        var previous = current == null ? null : manager.FindPackageForUser(string.Empty, current.Value.Name);
        string? development = null;
        bool added = signer != null && GameBarCertificates.Trust(signer, name);
        try
        {
            if (previous?.IsDevelopmentMode == true)
            {
                development = Path.Combine(previous.InstalledPath, "AppxManifest.xml");
                await CompleteAsync(manager.RemovePackageAsync(previous.Id.FullName, RemovalOptions.PreserveApplicationData), null);
            }
            await CompleteAsync(manager.AddPackageAsync(widget.Uri, dependencies, DeploymentOptions.ForceTargetApplicationShutdown), name);
            if (Find()?.Name != name) throw new InvalidOperationException(Get("The widget package could not be verified."));
        }
        catch
        {
            if (added && signer != null)
            {
                try { if (Find()?.Name != name) GameBarCertificates.UndoTrust(signer); }
                catch (Exception error) { Serilog.Log.Warning(error, "Could not remove the unused Game Bar certificate"); }
            }
            if (development != null && File.Exists(development))
            {
                try
                {
                    if (Find() == null)
                        await CompleteAsync(manager.RegisterPackageAsync(new Uri(development), null, DeploymentOptions.DevelopmentMode), current?.Name);
                }
                catch (Exception error) { Serilog.Log.Warning(error, "Could not restore the previous Game Bar registration"); }
            }
            throw;
        }
    }

    private static async Task CompleteAsync(IAsyncOperationWithProgress<DeploymentResult, DeploymentProgress> operation, string? expected)
    {
        var elapsed = Stopwatch.StartNew();
        while (operation.Status == AsyncStatus.Started)
        {
            await Task.Delay(200);
            if (elapsed.Elapsed < TimeSpan.FromSeconds(3)) continue;
            if (operation.Status == AsyncStatus.Started && Find()?.Name == expected) return;
            if (elapsed.Elapsed >= TimeSpan.FromSeconds(45))
            {
                operation.Cancel();
                try { await operation.AsTask().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception cancelled) when (cancelled is TimeoutException or OperationCanceledException)
                {
                    throw new InvalidOperationException(Get("This setting is unavailable."), cancelled);
                }
                return;
            }
        }
        var result = operation.GetResults();
        if (result.ExtendedErrorCode is { HResult: < 0 } error)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result.ErrorText) ? error.Message : result.ErrorText);
    }
}
