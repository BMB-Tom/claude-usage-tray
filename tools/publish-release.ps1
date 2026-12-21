<#
.SYNOPSIS
  Builds the setup exe and publishes it as a GitHub release, which installed copies of the
  app pick up as an update (they check the repository's latest release every few hours).

.EXAMPLE
  .\tools\publish-release.ps1 -Notes "Fixes scrolling; shows the Fable weekly limit."
  .\tools\publish-release.ps1 -NotesFile notes.md

  Bump <Version> in src\ClaudeUsageTray\ClaudeUsageTray.csproj first: the tag is v<Version>.
  Needs the GitHub CLI (gh), signed in with access to the repository.
#>
param(
    [string]$Notes,
    [string]$NotesFile,
    [ValidateSet('win-x64', 'win-arm64')]
    [string[]]$Runtime = @('win-x64')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
[xml]$xml = Get-Content (Join-Path $root 'src\ClaudeUsageTray\ClaudeUsageTray.csproj')
$version = @($xml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
$tag = "v$version"

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw 'GitHub CLI (gh) not found.' }
gh release view $tag *> $null
if ($LASTEXITCODE -eq 0) { throw "Release $tag already exists. Bump <Version> in the csproj first." }

# @(): with one runtime this must stay an array; a plain string would be splatted one character at a time.
$assets = @(foreach ($rid in $Runtime) {
    # Out-Host: the build's console output must not end up in the list of files to upload.
    & (Join-Path $PSScriptRoot 'build-installer.ps1') -Runtime $rid | Out-Host
    $file = Join-Path $root "artifacts\installer\ClaudeUsageTray-Setup-$version-$($rid.Split('-')[1]).exe"
    if (-not (Test-Path $file)) { throw "Setup not found: $file" }
    $file
})

$noteArgs = if ($NotesFile) { @('--notes-file', $NotesFile) } elseif ($Notes) { @('--notes', $Notes) } else { @('--generate-notes') }
gh release create $tag @assets --title "Claude Usage Tray $version" @noteArgs
if ($LASTEXITCODE) { throw "gh release create failed ($LASTEXITCODE)" }
Write-Host "Published $tag" -ForegroundColor Green
