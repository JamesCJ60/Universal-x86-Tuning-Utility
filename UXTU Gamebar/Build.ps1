param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string]$PackagePath,
    [string]$CertificateThumbprint
)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$version = '7.3.2607010'
$dependency = "microsoft.gaming.xboxgamebar.$version.nupkg"
$hash = 'quUy5br5spmlfolq68G+S3iYrmvrbJXZ5PnCibvX/Tn54ly1eF+NVH1ISXgOlJTjlVowO5f6h0FIAl+R02betw=='
$build = "$root\obj\x64\$Configuration"
$output = "$root\bin\x64\$Configuration"
$stage = "$build\Package"
$sdk = "$build\GameBar.$version"
$kit = '10.0.26100.0'

if (!$env:VCToolsInstallDir -or $env:VSCMD_ARG_TGT_ARCH -ne 'x64') {
    $vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
    $vs = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (!$vs) { throw 'Install the Visual Studio C++ x64 build tools.' }
    Import-Module "$vs\Common7\Tools\Microsoft.VisualStudio.DevShell.dll"
    Enter-VsDevShell -VsInstallPath $vs -SkipAutomaticLocation -DevCmdArguments "-arch=x64 -host_arch=x64 -winsdk=$kit"
}
$tools = "$env:WindowsSdkDir\bin\$kit\x64"
$metadata = "$env:WindowsSdkDir\UnionMetadata\$kit\Windows.winmd"
if (!(Test-Path -LiteralPath $metadata)) { throw "Install Windows SDK $kit." }
[void][IO.Directory]::CreateDirectory("$stage\GameBar")
[void][IO.Directory]::CreateDirectory($output)
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { "$env:USERPROFILE\.nuget\packages" }
if (!$PackagePath) {
    $PackagePath = "$cache\microsoft.gaming.xboxgamebar\$version\$dependency"
    if (!(Test-Path -LiteralPath $PackagePath)) { $PackagePath = "$build\$dependency" }
    if (!(Test-Path -LiteralPath $PackagePath)) {
        Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.gaming.xboxgamebar/$version/$dependency" -OutFile $PackagePath -UseBasicParsing
    }
}
$sha = [Security.Cryptography.SHA512]::Create()
try {
    $actual = [Convert]::ToBase64String($sha.ComputeHash([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $PackagePath).Path)))
    if ($actual -cne $hash) { throw "Unexpected contents for $dependency." }
} finally { $sha.Dispose() }
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (!(Test-Path -LiteralPath "$sdk\lib\uap10.0\Microsoft.Gaming.XboxGameBar.winmd")) {
    [IO.Compression.ZipFile]::ExtractToDirectory($PackagePath, $sdk)
}
$desktop = "$root\..\Universal x86 Tuning Utility"
$project = [xml][IO.File]::ReadAllText("$desktop\Universal x86 Tuning Utility.csproj")
$productVersion = [version]$project.SelectSingleNode('/Project/PropertyGroup/VersionPrefix').InnerText
$fileVersion = "$productVersion.0"
$versionFields = $fileVersion.Replace('.', ',')
$uiVersion = ($project.Project.ItemGroup.PackageReference | Where-Object Include -eq 'WPF-UI').Version
$ui = "$cache\wpf-ui\$uiVersion"
$assembly = "$ui\lib\net462\Wpf.Ui.dll"
if (![IO.File]::Exists($assembly)) { throw "Restore the desktop project's WPF-UI $uiVersion package before building the widget." }
$resources = [Resources.ResourceManager]::new('Wpf.Ui.g', [Reflection.Assembly]::LoadFile($assembly))
try {
    $font = $resources.GetStream('resources/fonts/fluentsystemicons-regular.ttf', [Globalization.CultureInfo]::InvariantCulture)
    if (!$font) { throw 'The Fluent System Icons font is missing from WPF-UI.' }
    $destination = [IO.File]::Create("$stage\GameBar\FluentSystemIcons-Regular.ttf")
    try { $font.CopyTo($destination) }
    finally { $destination.Dispose(); $font.Dispose() }
} finally { $resources.ReleaseAllResources() }
Copy-Item -LiteralPath "$ui\ThirdPartyNotices.txt" -Destination "$stage\GameBar" -Force
& "$tools\cppwinrt.exe" -input "$sdk\lib\uap10.0" -reference $metadata -output "$build\Generated"
if ($LASTEXITCODE) { throw 'Could not generate the Game Bar SDK headers.' }

$languageHeader = "$build\Generated\WidgetLanguages.h"
$languages = foreach ($file in Get-ChildItem "$desktop\Localization" -Filter '*.json') {
    $text = [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json
    $labels = @($file.BaseName, $text.Main, $text.Custom, $text.Adaptive, $text.Refresh, $text.'Open UXTU', $text.'Install UXTU')
    $values = foreach ($label in $labels) {
        if ([string]::IsNullOrWhiteSpace($label)) { throw "Missing widget translation in $($file.Name)." }
        'L"' + $label.Replace('\','\\').Replace('"','\"') + '"'
    }
    '{' + ($values -join ', ') + '},'
}
$source = $languages -join [Environment]::NewLine
if (![IO.File]::Exists($languageHeader) -or [IO.File]::ReadAllText($languageHeader) -cne $source) {
    [IO.File]::WriteAllText($languageHeader, $source)
}

$flags = @('/nologo','/std:c++20','/EHsc','/bigobj','/permissive-','/utf-8','/DUNICODE','/D_UNICODE','/MT','/W4','/guard:cf')
if ($Configuration -eq 'Debug') { $flags += @('/Od','/Zi',"/Fd$build\compile.pdb") } else { $flags += @('/O2','/DNDEBUG') }
$links = @('/nologo','/subsystem:windows','/incremental:no','/guard:cf','/dynamicbase','/nxcompat','windowsapp.lib')
if ($Configuration -eq 'Debug') { $links += '/debug' }
foreach ($target in 'Widget','Bridge') {
    $name = if ($target -eq 'Bridge') { 'UXTU.Gamebar.Bridge' } else { 'UXTU.Gamebar' }
    $options = @()
    $inputs = @("$root\$target.cpp","$root\Build.ps1")
    if ($target -eq 'Widget') {
        $options += '/appcontainer'
        $inputs += "$root\Panel.h", $languageHeader
    } else {
        $options += 'shell32.lib','advapi32.lib','version.lib','msi.lib'
    }
    $object = "$build\$target.obj"
    if (!(Test-Path -LiteralPath $object) -or (Get-Item -LiteralPath $inputs | Where-Object LastWriteTime -gt (Get-Item -LiteralPath $object).LastWriteTime)) {
        & cl.exe @flags /c "/I$build\Generated" "$root\$target.cpp" "/Fo$object"
        if ($LASTEXITCODE) { throw "Could not compile $target." }
    }
    $description = if ($target -eq 'Bridge') { 'UXTU Gamebar Bridge' } else { 'UXTU Gamebar' }
    $resource = @"
#include <verrsrc.h>
LANGUAGE 9, 2
VS_VERSION_INFO VERSIONINFO
FILEVERSION $versionFields
PRODUCTVERSION $versionFields
FILEOS VOS_NT_WINDOWS32
FILETYPE VFT_APP
BEGIN
    BLOCK "StringFileInfo"
    BEGIN
        BLOCK "080904B0"
        BEGIN
            VALUE "CompanyName", "JamesCJ60"
            VALUE "FileDescription", "$description"
            VALUE "FileVersion", "$fileVersion"
            VALUE "InternalName", "$name"
            VALUE "OriginalFilename", "$name.exe"
            VALUE "ProductName", "UXTU Gamebar"
            VALUE "ProductVersion", "$productVersion"
        END
    END
    BLOCK "VarFileInfo"
    BEGIN
        VALUE "Translation", 0x0809, 1200
    END
END
"@
    [IO.File]::WriteAllText("$build\$target.rc", $resource, [Text.Encoding]::ASCII)
    & "$tools\rc.exe" /nologo /fo "$build\$target.res" "$build\$target.rc"
    if ($LASTEXITCODE) { throw "Could not compile the version information for $target." }
    & link.exe @links @options $object "$build\$target.res" "/OUT:$stage\$name.exe" "/PDB:$build\$target.pdb"
    if ($LASTEXITCODE) { throw "Could not link $target." }
}
function Get-WidgetRevision([version]$Version) {
    $elapsed = [DateTime]::UtcNow - [DateTime]::new(2025, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
    $revision = [Math]::Max(1, [int][Math]::Floor($elapsed.TotalHours))
    foreach ($configurationName in 'Debug','Release') {
        $staged = "$root\obj\x64\$configurationName\Package\AppxManifest.xml"
        if ([IO.File]::Exists($staged)) {
            try {
                $saved = [Xml.XmlDocument]::new()
                $saved.XmlResolver = $null
                $saved.Load($staged)
                $last = $saved.Package.Identity.Version -as [version]
                if ($last -and $last.ToString(3) -eq $Version.ToString(3)) {
                    $revision = [Math]::Max($revision, $last.Revision + 1)
                }
            } catch [Xml.XmlException] {}
        }
        $previous = "$root\bin\x64\$configurationName\UXTU Gamebar.msix"
        if (![IO.File]::Exists($previous)) { continue }
        try {
            $archive = [IO.Compression.ZipFile]::OpenRead($previous)
            try {
                $entry = $archive.GetEntry('AppxManifest.xml')
                if (!$entry) { continue }
                $manifest = [Xml.XmlDocument]::new()
                $manifest.XmlResolver = $null
                $stream = $entry.Open()
                try { $manifest.Load($stream) }
                finally { $stream.Dispose() }
            } finally { $archive.Dispose() }
        } catch [IO.InvalidDataException], [Xml.XmlException] { continue }
        $last = $manifest.Package.Identity.Version -as [version]
        if ($last -and $last.Revision -ge 0 -and $last.ToString(3) -eq $Version.ToString(3)) {
            $revision = [Math]::Max($revision, $last.Revision + 1)
        }
    }
    if ($revision -gt 65535) { throw 'Increase VersionPrefix in the UXTU desktop project.' }
    $revision
}

$manifest = [xml][IO.File]::ReadAllText("$root\AppxManifest.xml")
$manifest.Package.Identity.Version = "$productVersion.$(Get-WidgetRevision $productVersion)"
$manifest.Save("$stage\AppxManifest.xml")
Copy-Item -LiteralPath "$sdk\lib\uap10.0\Microsoft.Gaming.XboxGameBar.winmd","$sdk\private\Microsoft.Gaming.XboxGameBar.Private.winmd" -Destination $stage
Copy-Item -Path "$sdk\runtimes\win10-x64\native\*" -Destination $stage
Add-Type -AssemblyName System.Drawing
function Write-GameBarIcons([string]$Directory) {
    [void][IO.Directory]::CreateDirectory($Directory)
    $width = 223
    $left = [Drawing.PointF[]]@(
        [Drawing.PointF]::new(0, 64.5)
        [Drawing.PointF]::new(30, 136)
        [Drawing.PointF]::new(67.5, 158.5)
        [Drawing.PointF]::new(100.5, 150.5)
    )
    foreach ($size in 16, 20, 24, 32, 44, 256) {
        $image = [Drawing.Bitmap]::new($size, $size)
        try {
            $graphics = [Drawing.Graphics]::FromImage($image)
            try {
                $graphics.SmoothingMode = [Drawing.Drawing2D.SmoothingMode]::AntiAlias
                $graphics.PixelOffsetMode = [Drawing.Drawing2D.PixelOffsetMode]::Half
                $scale = $size / $width
                $graphics.ScaleTransform($scale, $scale)
                foreach ($theme in 'icon', 'icon.light') {
                    $brush = if ($theme -eq 'icon') { [Drawing.Brushes]::White } else { [Drawing.Brushes]::Black }
                    $graphics.Clear([Drawing.Color]::Transparent)
                    $graphics.FillPolygon($brush, $left)
                    $outline = [Drawing.Pen]::new($brush, 1 / $scale)
                    try {
                        $outline.LineJoin = [Drawing.Drawing2D.LineJoin]::Bevel
                        $graphics.DrawPolygon($outline, $left)
                    } finally { $outline.Dispose() }
                    $reflection = $image.Clone()
                    try {
                        $reflection.RotateFlip([Drawing.RotateFlipType]::RotateNoneFlipX)
                        $graphics.DrawImage($reflection, 0, 0, $width, $width)
                    } finally { $reflection.Dispose() }
                    $image.Save("$Directory\$theme.targetsize-$size.png", [Drawing.Imaging.ImageFormat]::Png)
                }
            } finally { $graphics.Dispose() }
        } finally { $image.Dispose() }
    }
}

Write-GameBarIcons "$stage\GameBar\Icons"
$icon = [Drawing.Image]::FromFile("$desktop\Assets\applicationIcon-256.png")
try {
    foreach ($asset in @{ Icon=44; Store=50; Tile=150 }.GetEnumerator()) {
        $image = [Drawing.Bitmap]::new($icon,$asset.Value,$asset.Value)
        try { $image.Save("$stage\GameBar\$($asset.Key).png",[Drawing.Imaging.ImageFormat]::Png) }
        finally { $image.Dispose() }
    }
} finally { $icon.Dispose() }
$package = "$build\UXTU Gamebar.msix"
$publicKey = "$build\UXTU Gamebar.cer"
$marker = "$output\UXTU Gamebar.signer"
[IO.File]::Delete($marker)
try {
    & "$tools\makeappx.exe" pack /d $stage /p $package /o
    if ($LASTEXITCODE) { throw 'Could not package UXTU Gamebar.' }
    & "$root\Sign.ps1" -Package $package -SignTool "$tools\signtool.exe" -CertificateThumbprint $CertificateThumbprint
    Copy-Item -LiteralPath $package,$publicKey -Destination $output -Force
} finally {
    [IO.File]::Delete($package)
    [IO.File]::Delete($publicKey)
}
$signer = if ($CertificateThumbprint) { $CertificateThumbprint } else { 'auto' }
[IO.File]::WriteAllText($marker, $signer, [Text.Encoding]::ASCII)
Write-Output "$output\UXTU Gamebar.msix"
