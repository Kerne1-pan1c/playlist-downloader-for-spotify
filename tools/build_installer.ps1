[CmdletBinding()]
param(
    [string]$Version = "0.1.0"
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw "Version must use major.minor.patch format."
}

$repo = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$artifacts = Join-Path $repo "artifacts"
$cache = Join-Path $artifacts "installer-cache"
$payload = Join-Path $artifacts "installer-payload"
$output = Join-Path $artifacts "installer"
$tools = Join-Path $payload "tools"
$licenses = Join-Path $payload "licenses"
$iss = Join-Path $repo "installer\PlaylistDownloader.iss"

$compilerCommand = Get-Command ISCC.exe -ErrorAction SilentlyContinue
$compiler = if ($compilerCommand) { $compilerCommand.Source } else { $null }
if (-not $compiler) {
    foreach ($candidate in @(
        "$env:LOCALAPPDATA\Programs\Inno Setup 7\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 7\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 7\ISCC.exe",
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
    )) {
        if (Test-Path -LiteralPath $candidate) { $compiler = $candidate; break }
    }
}
if (-not $compiler) {
    throw "Inno Setup 6 or newer is required to build the installer. Install it, then rerun this script."
}

$sdk = (& dotnet --version).Trim()
if ($LASTEXITCODE -ne 0 -or [int]($sdk -split '\.')[0] -lt 10) {
    throw ".NET 10 SDK or newer is required to build the C# app (found $sdk)."
}

function Get-VerifiedDownload([string]$Name, [string]$Url, [string]$Sha256) {
    $path = Join-Path $cache $Name
    if (Test-Path -LiteralPath $path) {
        $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actual -ne $Sha256) { Remove-Item -LiteralPath $path -Force }
        else { return $path }
    }
    Write-Host "Downloading $Name"
    Invoke-WebRequest -Uri $Url -OutFile $path
    $actual = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actual -ne $Sha256) {
        Remove-Item -LiteralPath $path -Force
        throw "SHA-256 mismatch for $Name. Expected $Sha256, got $actual."
    }
    return $path
}

function Copy-ZipEntry([System.IO.Compression.ZipArchive]$Archive, [string]$EntryName, [string]$Destination) {
    $entry = $Archive.GetEntry($EntryName)
    if ($null -eq $entry) { throw "Required archive entry missing: $EntryName" }
    $input = $entry.Open()
    try {
        $target = [System.IO.File]::Create($Destination)
        try { $input.CopyTo($target) }
        finally { $target.Dispose() }
    }
    finally { $input.Dispose() }
}

New-Item -ItemType Directory -Path $cache, $output -Force | Out-Null
$dependencies = @(
    @{
        Name = "yt-dlp-2026.12.12.exe"
        Url = "https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.12/yt-dlp.exe"
        Sha256 = "4ecf269cf8d492df9a1e5c8b52658a2b531bb18cb7739045229707fa3d8c76b6"
    },
    @{
        Name = "node-v26.15.0-win-x64.zip"
        Url = "https://nodejs.org/dist/v26.15.0/node-v26.15.0-win-x64.zip"
        Sha256 = "879421a4c4fc4c77a55c8e12ac1e1dadb3c4d4a52292d89d86a853468ba97f53"
    },
    @{
        Name = "ffmpeg-n8.1.4-24-ge1b5b997de-win64-lgpl-shared-8.1.zip"
        Url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-12-14-12-45/ffmpeg-n8.1.4-24-ge1b5b997de-win64-lgpl-shared-8.1.zip"
        Sha256 = "569c3f3e57bce861ed25c5396a9ee6a24e0583d68a099109d65fe06f78f59a53"
    }
)

$ytDlp = Get-VerifiedDownload $dependencies[0].Name $dependencies[0].Url $dependencies[0].Sha256
$nodeZip = Get-VerifiedDownload $dependencies[1].Name $dependencies[1].Url $dependencies[1].Sha256
$ffmpegZip = Get-VerifiedDownload $dependencies[2].Name $dependencies[2].Url $dependencies[2].Sha256
$ytLicense = Get-VerifiedDownload "yt-dlp-2026.12.12-LICENSE.txt" `
    "https://raw.githubusercontent.com/yt-dlp/yt-dlp/2026.12.12/LICENSE" `
    "7e12e5df4bae12cb21581ba157ced20e1986a0508dd10d0e8a4ab9a4cf94e85c"
$buildLicense = Get-VerifiedDownload "BtbN-FFmpeg-Builds-LICENSE.txt" `
    "https://raw.githubusercontent.com/BtbN/FFmpeg-Builds/master/LICENSE" `
    "3a8df6889e4d5487b75f58326ef816df31ea49649d8f7146efda860b8167a964"

if (Test-Path -LiteralPath $payload) {
    $payloadFull = [System.IO.Path]::GetFullPath($payload)
    $artifactsFull = [System.IO.Path]::GetFullPath($artifacts) + [System.IO.Path]::DirectorySeparatorChar
    if (-not $payloadFull.StartsWith($artifactsFull, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean a payload directory outside artifacts."
    }
    Remove-Item -LiteralPath $payloadFull -Recurse -Force
}
New-Item -ItemType Directory -Path $payload, $tools, $licenses -Force | Out-Null

$publishArgs = @(
    "publish", (Join-Path $repo "app\PlaylistDownloader.csproj"),
    "-c", "Release", "-r", "win-x64", "--self-contained", "true",
    "-p:PublishSingleFile=true", "-p:IncludeNativeLibrariesForSelfExtract=true",
    "-p:DebugType=None", "-p:Version=$Version",
    "-o", $payload
)
& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

Copy-Item -LiteralPath $ytDlp -Destination (Join-Path $tools "yt-dlp.exe")

Add-Type -AssemblyName System.IO.Compression.FileSystem
$nodeArchive = [System.IO.Compression.ZipFile]::OpenRead($nodeZip)
try {
    Copy-ZipEntry $nodeArchive "node-v26.15.0-win-x64/node.exe" (Join-Path $tools "node.exe")
    Copy-ZipEntry $nodeArchive "node-v26.15.0-win-x64/LICENSE" (Join-Path $licenses "Node-LICENSE.txt")
}
finally { $nodeArchive.Dispose() }

$ffmpegArchive = [System.IO.Compression.ZipFile]::OpenRead($ffmpegZip)
try {
    $prefix = "ffmpeg-n8.1.4-24-ge1b5b997de-win64-lgpl-shared-8.1/bin/"
    foreach ($entry in $ffmpegArchive.Entries | Where-Object { $_.FullName.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase) -and -not $_.FullName.EndsWith("/") }) {
        $name = [System.IO.Path]::GetFileName($entry.FullName)
        if ($name -eq "ffmpeg.exe" -or $name -eq "ffprobe.exe" -or $name.EndsWith(".dll")) {
            Copy-ZipEntry $ffmpegArchive $entry.FullName (Join-Path $tools $name)
        }
    }
    Copy-ZipEntry $ffmpegArchive "ffmpeg-n8.1.4-24-ge1b5b997de-win64-lgpl-shared-8.1/LICENSE.txt" `
        (Join-Path $licenses "FFmpeg-LICENSE.txt")
}
finally { $ffmpegArchive.Dispose() }

Copy-Item -LiteralPath $ytLicense -Destination (Join-Path $licenses "yt-dlp-LICENSE.txt")
Copy-Item -LiteralPath $buildLicense -Destination (Join-Path $licenses "BtbN-Build-LICENSE.txt")
Copy-Item -LiteralPath (Join-Path $repo "THIRD_PARTY_NOTICES.md") -Destination $payload

foreach ($required in @("PlaylistDownloader.exe", "tools\yt-dlp.exe", "tools\node.exe", "tools\ffmpeg.exe", "tools\ffprobe.exe")) {
    if (-not (Test-Path -LiteralPath (Join-Path $payload $required))) {
        throw "Installer payload is missing $required."
    }
}

$setupArgs = @(
    "/DAppVersion=$Version",
    "/DPayloadDir=$payload",
    "/DOutputDir=$output",
    "/DRepoDir=$repo",
    $iss
)
& $compiler @setupArgs
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }

$setup = Join-Path $output "PlaylistDownloaderForSpotify-Setup-$Version-win-x64.exe"
if (-not (Test-Path -LiteralPath $setup)) { throw "Installer was not created: $setup" }
Write-Host "Installer ready: $setup"
