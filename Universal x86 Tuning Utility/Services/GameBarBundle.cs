using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;

namespace Universal_x86_Tuning_Utility.Services;

internal sealed class GameBarBundle : IDisposable
{
    internal const string Widget = "UXTU.Gamebar.msix";
    internal const string Framework = "UXTU.VCLibs.appx";
    internal const string WinUI = "UXTU.WinUI.appx";
    private const string Certificate = "UXTU.Gamebar.cer";
    private const string Publisher = "CN=JamesCJ60";
    private readonly FileStream file;
    internal Uri Uri => new(file.Name);
    internal X509Certificate2? VerifySigner() => Verify(file);

    internal static bool IsAvailable => typeof(GameBarBundle).Assembly.GetManifestResourceInfo(Widget) != null;
    internal static bool ManagesTrust => typeof(GameBarBundle).Assembly.GetManifestResourceInfo(Certificate) != null;

    private static Stream Open(string name) => typeof(GameBarBundle).Assembly.GetManifestResourceStream(name)
        ?? throw InvalidPackage();

    private static InvalidDataException InvalidPackage() => new(LocalizationService.Get("The widget package could not be verified."));

    internal static Version ReadVersion()
    {
        using var package = Open(Widget);
        using var archive = new ZipArchive(package);
        using var manifest = archive.GetEntry("AppxManifest.xml")?.Open() ?? throw InvalidPackage();
        var root = XElement.Load(manifest);
        var id = root.Element(root.Name.Namespace + "Identity");
        if ((string?)id?.Attribute("Name") != GameBarPackage.Identity ||
            (string?)id.Attribute("Publisher") != Publisher || (string?)id.Attribute("ProcessorArchitecture") != "x64" ||
            !Version.TryParse((string?)id.Attribute("Version"), out var version) || version.Revision < 0)
            throw InvalidPackage();
        return version;
    }

    private static X509Certificate2? Verify(Stream package)
    {
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, true);
        using var signature = archive.GetEntry("AppxSignature.p7x")?.Open() ?? throw InvalidPackage();
        using var bytes = new MemoryStream();
        signature.CopyTo(bytes);
        var data = bytes.GetBuffer().AsSpan(0, (int)bytes.Length);
        if (data.Length <= 4 || BitConverter.ToUInt32(data) != 0x58434B50) throw InvalidPackage();
        var cms = new SignedCms();
        cms.Decode(data[4..]);
        cms.CheckSignature(true);
        if (cms.SignerInfos.Count != 1 || cms.SignerInfos[0].DigestAlgorithm.Value != "2.16.840.1.101.3.4.2.1" ||
            cms.SignerInfos[0].Certificate is not { } signer ||
            signer.Subject != Publisher || signer.NotBefore > DateTime.Now || signer.NotAfter < DateTime.Now)
            throw InvalidPackage();
        if (!ManagesTrust) return null;

        using var expected = Open(Certificate);
        if (!SHA256.HashData(expected).AsSpan().SequenceEqual(signer.GetCertHash(HashAlgorithmName.SHA256)) ||
            !IsWidgetCertificate(signer)) throw InvalidPackage();
        return signer;
    }

    internal static bool IsWidgetCertificate(X509Certificate2 certificate)
    {
        var usage = certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().SingleOrDefault()?.EnhancedKeyUsages;
        return certificate.Subject == Publisher && certificate.Issuer == Publisher && !certificate.HasPrivateKey &&
            certificate.Extensions.OfType<X509BasicConstraintsExtension>().SingleOrDefault()?.CertificateAuthority == false &&
            certificate.Extensions.OfType<X509KeyUsageExtension>().SingleOrDefault()?.KeyUsages == X509KeyUsageFlags.DigitalSignature &&
            usage?.Count == 1 && usage[0].Value == "1.3.6.1.5.5.7.3.3";
    }

    internal GameBarBundle(string name)
    {
        using var source = Open(name);
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + Path.GetExtension(name));
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output) source.CopyTo(output);
            file = File.OpenRead(path);
            source.Position = 0;
            if (!SHA256.HashData(source).AsSpan().SequenceEqual(SHA256.HashData(file))) throw InvalidPackage();
            file.Position = 0;
        }
        catch
        {
            file?.Dispose();
            File.Delete(path);
            throw;
        }
    }

    public void Dispose()
    {
        file.Dispose();
        try { File.Delete(file.Name); }
        catch (IOException error) { Serilog.Log.Warning(error, "Could not remove {File}", file.Name); }
    }
}
