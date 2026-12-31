using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Windows.Management.Deployment;

namespace Universal_x86_Tuning_Utility.Services;

internal static class GameBarCertificates
{
    private const string Ownership = @"SOFTWARE\UXTU\Gamebar\Certificates";

    internal static bool Trust(X509Certificate2 certificate, string packageName)
    {
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        if (store.Certificates.Cast<X509Certificate2>().Any(c => c.RawDataMemory.Span.SequenceEqual(certificate.RawDataMemory.Span)))
            return false;

        using var records = Registry.LocalMachine.CreateSubKey(Ownership);
        var hash = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        records.SetValue(hash, packageName);
        try
        {
            store.Add(certificate);
            return true;
        }
        catch
        {
            records.DeleteValue(hash, false);
            throw;
        }
    }

    internal static void UndoTrust(X509Certificate2 certificate)
    {
        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        store.Remove(certificate);
        using var records = Registry.LocalMachine.OpenSubKey(Ownership, true);
        records?.DeleteValue(certificate.GetCertHashString(HashAlgorithmName.SHA256), false);
    }

    private static IEnumerable<string> Unused(RegistryKey records, PackageManager manager, string? current = null)
    {
        HashSet<string>? installed = null;
        foreach (var hash in records.GetValueNames())
        {
            if (records.GetValue(hash) is not string name || string.Equals(name, current, StringComparison.OrdinalIgnoreCase))
                continue;
            installed ??= manager.FindPackages(GameBarPackage.Family).Select(package => package.Id.FullName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!installed.Contains(name)) yield return hash;
        }
    }

    internal static bool NeedsCleanup()
    {
        using var records = Registry.LocalMachine.OpenSubKey(Ownership);
        return records is { ValueCount: > 0 } && Unused(records, new PackageManager()).Any();
    }

    internal static void RemoveUnused(PackageManager manager, string? current)
    {
        using var records = Registry.LocalMachine.OpenSubKey(Ownership, true);
        if (records == null || records.ValueCount == 0) return;
        var unused = Unused(records, manager, current).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (unused.Count == 0) return;

        using var store = new X509Store(StoreName.TrustedPeople, StoreLocation.LocalMachine);
        store.Open(OpenFlags.ReadWrite);
        foreach (var certificate in store.Certificates)
        {
            using (certificate)
            {
                if (unused.Contains(certificate.GetCertHashString(HashAlgorithmName.SHA256)) &&
                    GameBarBundle.IsWidgetCertificate(certificate))
                    store.Remove(certificate);
            }
        }
        foreach (var hash in unused) records.DeleteValue(hash, false);
    }
}
