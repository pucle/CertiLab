<#
.SYNOPSIS
  Generates update-files.json (per-file SHA-256 manifest) and optionally CertiLab-AppPatch.zip
  for CertiLab's Hybrid Delta + Full Installer Fallback auto-update pipeline.

.EXAMPLE
  ./Installer/Generate-UpdateManifest.ps1 -SourceDir Release/_inno_stage -OutDir Release -Version 2.0.1 `
      -FullInstallerPath Release/CertiLab-Setup.exe `
      -BaseDownloadUrl "https://github.com/<owner>/<repo>/releases/download/addin-latest"
#>
param(
    [Parameter(Mandatory = $true)][string]$SourceDir,
    [Parameter(Mandatory = $true)][string]$OutDir,
    [Parameter(Mandatory = $false)][string]$Version = "",
    [Parameter(Mandatory = $false)][string]$MinDeltaVersion = "2.0.0",
    [Parameter(Mandatory = $false)][switch]$RequiresFullInstaller,
    [Parameter(Mandatory = $false)][string]$FullInstallerPath = "",
    [Parameter(Mandatory = $false)][string]$FullInstallerUrl = "",
    [Parameter(Mandatory = $false)][string]$PatchArchiveName = "CertiLab-AppPatch.zip",
    [Parameter(Mandatory = $false)][string]$BaseDownloadUrl = "",
    [Parameter(Mandatory = $false)][string[]]$RemovedFiles = @(),
    [Parameter(Mandatory = $false)][switch]$SkipPatchZip
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if (-not (Test-Path $SourceDir)) {
    throw "SourceDir not found: $SourceDir"
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    $verFile = Join-Path $PSScriptRoot "..\VERSION"
    if (Test-Path $verFile) {
        $Version = (Get-Content $verFile -Raw).Trim()
    } else {
        $Version = "2.0.0"
    }
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$fullSource = (Resolve-Path $SourceDir).Path.TrimEnd('\', '/')

# Optional lightweight app patch archive (no Inno wizard overhead)
$patchZipPath = Join-Path $OutDir $PatchArchiveName
$patchSha = ""
$patchSize = 0
if (-not $SkipPatchZip) {
    if (Test-Path $patchZipPath) { Remove-Item $patchZipPath -Force }
    Compress-Archive -Path (Join-Path $fullSource "*") -DestinationPath $patchZipPath -CompressionLevel Optimal
    $patchSha = (Get-FileHash $patchZipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $patchSize = (Get-Item $patchZipPath).Length
    Set-Content -Path "$patchZipPath.sha256" -Value "$patchSha  $PatchArchiveName" -Encoding ASCII
}

$fullSha = ""
$fullSize = 0
if (-not [string]::IsNullOrWhiteSpace($FullInstallerPath) -and (Test-Path $FullInstallerPath)) {
    $fullSha = (Get-FileHash $FullInstallerPath -Algorithm SHA256).Hash.ToLowerInvariant()
    $fullSize = (Get-Item $FullInstallerPath).Length
}

# Build per-file SHA-256 inventory
$entries = @()
Get-ChildItem -Path $fullSource -Recurse -File | Sort-Object FullName | ForEach-Object {
    $rel = $_.FullName.Substring($fullSource.Length + 1).Replace('\', '/')
    # Skip installer-only helper files not part of app runtime
    if ($rel -match '^(unins\d+\.(exe|dat)|install-lang\.txt)$') { return }
    $hash = (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $kind = "core"
    if ($rel -match '\.xll$' -or $rel -match '^AddIn/') {
        $kind = "excel_addin"
    } elseif ($rel -match '\.json$') {
        $kind = "data"
    }
    $item = [ordered]@{
        path   = $rel
        sha256 = $hash
        size   = $_.Length
        kind   = $kind
    }
    $entries += $item
}

$cleanBase = $BaseDownloadUrl.TrimEnd('/')
$patchUrl = if ($cleanBase -and -not $SkipPatchZip) { "$cleanBase/$PatchArchiveName" } else { "" }
if ([string]::IsNullOrWhiteSpace($FullInstallerUrl) -and $cleanBase) {
    $FullInstallerUrl = "$cleanBase/CertiLab-Setup.exe"
}

$manifest = [ordered]@{
    schemaVersion         = 1
    version               = $Version
    generatedAtUtc        = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    minDeltaVersion       = $MinDeltaVersion
    requiresFullInstaller = [bool]$RequiresFullInstaller
    fullInstallerUrl      = $FullInstallerUrl
    fullInstallerSha256   = $fullSha
    fullInstallerSize     = $fullSize
    patchArchiveUrl       = $patchUrl
    patchArchiveSha256    = $patchSha
    patchArchiveSize      = $patchSize
    files                 = $entries
    removedFiles          = @($RemovedFiles)
}

$manifestPath = Join-Path $OutDir "update-files.json"
$manifest | ConvertTo-Json -Depth 6 | Set-Content -Path $manifestPath -Encoding UTF8
Write-Host "Generated $manifestPath ($($entries.Count) files, version=$Version)"
if (-not $SkipPatchZip) {
    Write-Host "Generated $patchZipPath ($patchSize bytes, sha256=$patchSha)"
}
