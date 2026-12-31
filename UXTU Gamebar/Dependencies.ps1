param([Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$folder = "$PSScriptRoot\obj\VCLibs"
$name = 'Microsoft.VCLibs.x64.14.00.appx'
$url = 'https://github.com/microsoft/winget-cli/releases/download/v1.12.350/DesktopAppInstaller_Dependencies.zip'
$archiveHash = '906CAD3B2BE067D816B20EA4EB1DF541F8A23AC4A4AA9FED70CE675CD918E6A6'
$packageHash = '9C17B521F9D690A1F504DA5108ED6EEC5669EB3A8FD1331EEF43E40D84E74283'
Add-Type -AssemblyName System.IO.Compression.FileSystem
Import-Module "$PSHOME\Modules\Microsoft.PowerShell.Security\Microsoft.PowerShell.Security.psd1"

function Get-PackageHash([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
    finally { $sha.Dispose(); $stream.Dispose() }
}

function Test-WinUIFramework([string]$Path) {
    if (![IO.File]::Exists($Path)) { return $false }
    $publisher = 'CN=Microsoft Corporation, O=Microsoft Corporation, L=Redmond, S=Washington, C=US'
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -cne $publisher) { return $false }
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $stream = $archive.GetEntry('AppxManifest.xml').Open()
        $manifest = [Xml.XmlDocument]::new()
        $manifest.XmlResolver = $null
        try { $manifest.Load($stream) }
        finally { $stream.Dispose() }
        $id = $manifest.Package.Identity
        return $id.Name -ceq 'Microsoft.UI.Xaml.2.8' -and $id.ProcessorArchitecture -ceq 'x64' -and
            $id.Publisher -ceq $publisher -and [version]$id.Version -ge [version]'8.2208.12001.0' -and
            $manifest.Package.Properties.Framework -eq 'true'
    } finally { $archive.Dispose() }
}

[void][IO.Directory]::CreateDirectory($folder)
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$cached = "$folder\$name"
if (![IO.File]::Exists($cached) -or (Get-PackageHash $cached) -ne $packageHash) {
    $download = "$folder\$([Guid]::NewGuid()).zip"
    try {
        Invoke-WebRequest $url -UseBasicParsing -OutFile $download
        if ((Get-PackageHash $download) -ne $archiveHash) {
            throw 'The Microsoft Visual C++ download could not be verified.'
        }
        $archive = [IO.Compression.ZipFile]::OpenRead($download)
        try {
            $entry = $archive.Entries | Where-Object { $_.FullName.Replace('\','/') -eq 'x64/Microsoft.VCLibs.140.00_14.0.33519.0_x64.appx' }
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $cached, $true)
        } finally { $archive.Dispose() }
    } finally { [IO.File]::Delete($download) }
}
$target = "$OutputDirectory\$name"
[IO.File]::Copy($cached, $target, $true)
if ((Get-PackageHash $target) -ne $packageHash) {
    [IO.File]::Delete($target)
    throw 'The Microsoft Visual C++ package could not be verified.'
}
[IO.File]::SetLastWriteTimeUtc($target, [DateTime]::UtcNow)

$winUI = 'Microsoft.UI.Xaml.2.8.appx'
$cached = "$folder\$winUI"
if (!(Test-WinUIFramework $cached)) {
    $download = "$folder\$([Guid]::NewGuid()).nupkg"
    try {
        Invoke-WebRequest 'https://api.nuget.org/v3-flatcontainer/microsoft.ui.xaml/2.8.7/microsoft.ui.xaml.2.8.7.nupkg' -UseBasicParsing -OutFile $download
        $archive = [IO.Compression.ZipFile]::OpenRead($download)
        try {
            $entry = $archive.GetEntry("tools/AppX/x64/Release/$winUI")
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $cached, $true)
        } finally { $archive.Dispose() }
    } finally { [IO.File]::Delete($download) }
}
$target = "$OutputDirectory\$winUI"
[IO.File]::Copy($cached, $target, $true)
if (!(Test-WinUIFramework $target)) {
    [IO.File]::Delete($target)
    throw 'The Microsoft UI XAML package could not be verified.'
}
[IO.File]::SetLastWriteTimeUtc($target, [DateTime]::UtcNow)
