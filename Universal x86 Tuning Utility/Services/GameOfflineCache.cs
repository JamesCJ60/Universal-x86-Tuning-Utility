using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Universal_x86_Tuning_Utility.Models;

namespace Universal_x86_Tuning_Utility.Services;

internal static class GameOfflineCache
{
    internal sealed record Catalogue(DateTimeOffset Saved, GameStoreGame[] Games);
    private const int MaxDataSize = 4 * 1024 * 1024;
    private const int MaxImageSize = 6 * 1024 * 1024;
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };
    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "UXTU", "Games", "Cache-v1");
    private static readonly SemaphoreSlim DataWrite = new(1, 1);
    private static readonly object ImageWrite = new();
    private static int _dataWrites, _imageWrites;

    private enum Connectivity { Unknown, None, Local, Internet, CaptivePortal, Hidden }

    [StructLayout(LayoutKind.Sequential, Size = 12)]
    private struct ConnectivityHint
    {
        public Connectivity Level;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetNetworkConnectivityHint(out ConnectivityHint hint);

    private static readonly bool UseConnectivityHint = ProbingEnabled();

    private static bool ProbingEnabled()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)) return false;
        try
        {
            return Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\Windows\NetworkConnectivityStatusIndicator", "NoActiveProbe", 0) is not 1 &&
                Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\NlaSvc\Parameters\Internet", "EnableActiveProbing", 1) is not 0;
        }
        catch (Exception error) when (error is IOException or System.Security.SecurityException or UnauthorizedAccessException) { return false; }
    }

    internal static bool NetworkAvailable
    {
        get
        {
            try
            {
                if (UseConnectivityHint && GetNetworkConnectivityHint(out var hint) == 0 && hint.Level != Connectivity.Unknown)
                    return hint.Level == Connectivity.Internet;
            }
            catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException) { }
            try { return NetworkInterface.GetIsNetworkAvailable(); }
            catch (NetworkInformationException) { return true; }
        }
    }

    private static string PathFor(string key, bool image)
    {
        if (!image) key = $"{RegionInfo.CurrentRegion.TwoLetterISORegionName}\n{CultureInfo.CurrentUICulture.Name}\n{key}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(Root, image ? "Images" : "Data", hash + (image ? ".img" : ".json"));
    }

    private static bool CacheError(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException or JsonException or NotSupportedException;

    internal static Task<T?> ReadAsync<T>(string key, CancellationToken token) where T : class => Task.Run(() =>
    {
        try
        {
            using var stream = File.Open(PathFor(key, false), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return stream.Length is > 0 and <= MaxDataSize ? JsonSerializer.Deserialize<T>(stream, Options) : null;
        }
        catch (Exception error) when (CacheError(error)) { return null; }
    }, token);

    internal static async Task SaveAsync<T>(string key, T data)
    {
        await DataWrite.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() =>
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Options);
                if (bytes.Length <= MaxDataSize) Write(PathFor(key, false), bytes, false);
            }).ConfigureAwait(false);
        }
        catch (Exception error) when (CacheError(error)) { }
        finally { DataWrite.Release(); }
    }

    internal static string ImagePath(string key) => PathFor(key, true);

    internal static void SaveImage(string key, byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxImageSize) return;
        try { lock (ImageWrite) Write(ImagePath(key), bytes, true); }
        catch (Exception error) when (CacheError(error)) { }
    }

    private static void Write(string path, byte[] bytes, bool image)
    {
        if (!Path.IsPathFullyQualified(path)) return;
        var dir = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
        if ((image ? _imageWrites++ : _dataWrites++) % 16 != 0) return;
        long remaining = (image ? 128L : 32L) * 1024 * 1024;
        int count = 0;
        foreach (var file in dir.EnumerateFiles(image ? "*.img" : "*.json").OrderByDescending(item => item.LastWriteTimeUtc))
        {
            if (Path.GetFileNameWithoutExtension(file.Name) is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit)) continue;
            remaining -= file.Length;
            if (++count > 2048 || remaining < 0) file.Delete();
        }
    }
}
