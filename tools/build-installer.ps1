<#
.SYNOPSIS
  Publishes Claude Usage Tray as a self-contained, trimmed Release build and
  packages it into a per-user setup exe with Inno Setup 6.

.EXAMPLE
  .\tools\build-installer.ps1                 # x64 (default)
  .\tools\build-installer.ps1 -Runtime win-arm64
  .\tools\build-installer.ps1 -NoTrim         # skip IL trimming (larger, for troubleshooting)
  .\tools\build-installer.ps1 -Version 1.0.9  # override the csproj version (e.g. to test in-app updates)

  Output: artifacts\installer\ClaudeUsageTray-Setup-<version>-<arch>.exe
  Needs the .NET 10 SDK and Inno Setup 6 (winget install JRSoftware.InnoSetup).
#>
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string]$Runtime = 'win-x64',
    [switch]$NoTrim,
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$proj = Join-Path $root 'src\ClaudeUsageTray\ClaudeUsageTray.csproj'
$iss = Join-Path $root 'installer\ClaudeUsageTray.iss'
$arch = $Runtime.Split('-')[1]
$appDir = Join-Path $root "artifacts\installer\app-$arch"

# dotnet: the first one that has a .NET 10 SDK (PATH may only hold a runtime-only install).
$dotnet = @(
    (Get-Command dotnet -ErrorAction SilentlyContinue).Source,
    "$env:USERPROFILE\.dotnet\dotnet.exe",
    "$env:ProgramFiles\dotnet\dotnet.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Where-Object {
    $env:DOTNET_ROOT = Split-Path $_
    @(& $_ --list-sdks 2>$null) -match '^10\.'
} | Select-Object -First 1
if (-not $dotnet) { throw '.NET 10 SDK not found. Install it from https://dotnet.microsoft.com/download/dotnet/10.0' }
$env:DOTNET_ROOT = Split-Path $dotnet

$iscc = @(
    (Get-Command iscc -ErrorAction SilentlyContinue).Source,
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 not found. Install it with: winget install JRSoftware.InnoSetup' }

[xml]$xml = Get-Content $proj
$version = if ($Version) { $Version } else { @($xml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0] }
if (-not $version) { $version = '1.0.0' }

Write-Host "Publishing $Runtime v$version (self-contained$(if (-not $NoTrim) { ', trimmed' }))..." -ForegroundColor Cyan
if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force }
$trim = if ($NoTrim) { 'false' } else { 'true' }
& $dotnet publish $proj -c Release -r $Runtime -o $appDir -nologo `
    -p:SelfContained=true -p:PublishTrimmed=$trim -p:TrimMode=partial "-p:Version=$version"
if ($LASTEXITCODE) { throw "dotnet publish failed ($LASTEXITCODE)" }

Write-Host 'Building setup...' -ForegroundColor Cyan
& $iscc /Q "/DAppVersion=$version" "/DAppArch=$arch" "/DSourceDir=$appDir" $iss
if ($LASTEXITCODE) { throw "Inno Setup failed ($LASTEXITCODE)" }

$setup = Join-Path $root "artifacts\installer\ClaudeUsageTray-Setup-$version-$arch.exe"
Write-Host ("Done: {0} ({1:N1} MB)" -f $setup, ((Get-Item $setup).Length / 1MB)) -ForegroundColor Green
