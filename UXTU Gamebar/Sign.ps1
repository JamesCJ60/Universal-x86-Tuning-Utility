using namespace System.Security.AccessControl
using namespace System.Security.Cryptography
using namespace System.Security.Cryptography.X509Certificates

param(
    [Parameter(Mandatory)][string]$Package,
    [Parameter(Mandatory)][string]$SignTool,
    [string]$CertificateThumbprint
)
$ErrorActionPreference = 'Stop'

function New-WidgetCertificate([RSA]$Key) {
    $request = [CertificateRequest]::new('CN=JamesCJ60', $Key, [HashAlgorithmName]::SHA256, [RSASignaturePadding]::Pkcs1)
    $request.CertificateExtensions.Add([X509BasicConstraintsExtension]::new($false, $false, 0, $true))
    $request.CertificateExtensions.Add([X509KeyUsageExtension]::new([X509KeyUsageFlags]::DigitalSignature, $true))
    $usage = [OidCollection]::new()
    [void]$usage.Add([Oid]::new('1.3.6.1.5.5.7.3.3'))
    $request.CertificateExtensions.Add([X509EnhancedKeyUsageExtension]::new($usage, $true))
    $now = [DateTimeOffset]::UtcNow
    $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddYears(5))
}

function Set-WidgetSignature([X509Certificate2]$Certificate) {
    $pfx = Join-Path ([IO.Path]::GetTempPath()) "$([Guid]::NewGuid()).pfx"
    $password = [Guid]::NewGuid().ToString('N')
    $security = [FileSecurity]::new()
    $security.SetAccessRuleProtection($true, $false)
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $security.AddAccessRule([FileSystemAccessRule]::new($user, 'FullControl', 'Allow'))
    $stream = if ($PSVersionTable.PSEdition -eq 'Desktop') {
        [IO.FileStream]::new($pfx, 'CreateNew', [FileSystemRights]::FullControl, 'None', 4096, 'None', $security)
    } else {
        [IO.FileSystemAclExtensions]::Create([IO.FileInfo]::new($pfx), 'CreateNew', 'FullControl', 'None', 4096, 'None', $security)
    }
    try {
        try {
            $bytes = $Certificate.Export([X509ContentType]::Pfx, $password)
            $stream.Write($bytes, 0, $bytes.Length)
        } finally { $stream.Dispose() }
        & $SignTool sign /f $pfx /p $password /fd SHA256 $Package
        if ($LASTEXITCODE) { throw 'Could not sign UXTU Gamebar.' }
    } finally { [IO.File]::Delete($pfx) }
}

function Get-WidgetSigner {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    Add-Type -AssemblyName System.Security
    $archive = [IO.Compression.ZipFile]::OpenRead($Package)
    try {
        $entry = $archive.GetEntry('AppxSignature.p7x')
        if (!$entry) { throw 'The widget package has no signature.' }
        $reader = [IO.BinaryReader]::new($entry.Open())
        try {
            if ($reader.ReadUInt32() -ne 0x58434B50) { throw 'Invalid widget signature header.' }
            $signature = [Pkcs.SignedCms]::new()
            $signature.Decode($reader.ReadBytes($entry.Length - 4))
            $signature.CheckSignature($true)
            if ($signature.SignerInfos.Count -ne 1 -or $signature.SignerInfos[0].DigestAlgorithm.Value -ne '2.16.840.1.101.3.4.2.1') {
                throw 'The widget requires a single SHA-256 signature.'
            }
            $signature.SignerInfos[0].Certificate
        } finally { $reader.Dispose() }
    } finally { $archive.Dispose() }
}

$certificate = $null
$key = $null
try {
    if ($CertificateThumbprint) {
        if ($CertificateThumbprint -notmatch '^[a-f0-9]{40}$') { throw 'Invalid signing certificate thumbprint.' }
        $store = [X509Store]::new([StoreName]::My, [StoreLocation]::CurrentUser)
        try {
            $store.Open([OpenFlags]::OpenExistingOnly)
            $certificate = $store.Certificates.Find([X509FindType]::FindByThumbprint, $CertificateThumbprint, $false)[0]
        } finally { $store.Dispose() }
        if (!$certificate) { throw 'The signing certificate was not found.' }
        & $SignTool sign /sha1 $CertificateThumbprint /fd SHA256 $Package
        if ($LASTEXITCODE) { throw 'Could not sign UXTU Gamebar.' }
    } else {
        $key = [RSACng]::new(3072)
        $certificate = New-WidgetCertificate $key
        Set-WidgetSignature $certificate
    }
    $signer = Get-WidgetSigner
    if (!$signer -or $signer.GetCertHashString([HashAlgorithmName]::SHA256) -cne $certificate.GetCertHashString([HashAlgorithmName]::SHA256)) {
        throw 'The widget signature does not match its signing certificate.'
    }
    [IO.File]::WriteAllBytes([IO.Path]::ChangeExtension($Package, '.cer'), $signer.RawData)
} finally {
    if ($certificate) { $certificate.Dispose() }
    if ($key) { $key.Dispose() }
}
