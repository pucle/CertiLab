<#
  CertiLab Installer Prerequisite Helper (Windows 10/11, Admin & Non-Admin)
  - Installs Microsoft Edge WebView2 Evergreen Runtime silently (supports per-user non-admin install).
  - Installs .NET 8 WindowsDesktop Runtime matching Office bitness (x64 or x86) for Excel-DNA CertiLab.xll:
    * Admin mode: official Microsoft WindowsDesktop installer (/install /quiet /norestart).
    * Non-Admin fallback: official Microsoft portable ZIPs into %LOCALAPPDATA%\CertiLab\dotnet(-x86)
      + sets user DOTNET_ROOT / DOTNET_ROOT(x86) (broadcasting WM_SETTINGCHANGE so Excel picks it up immediately).
  - Never throws fatal errors on offline machines so self-contained CertiLab Desktop always finishes installing.
#>
param(
    [string]$ExcelArch = "x64",
    [switch]$NeedNet8,
    [switch]$NeedWebView2,
    [switch]$IsAdmin
)

$ErrorActionPreference = "Stop"
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
} catch { }

function Test-WebView2Present {
    foreach ($rp in @(
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}",
        "HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}",
        "HKCU:\Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
    )) {
        try {
            $pv = (Get-ItemProperty -LiteralPath $rp -ErrorAction SilentlyContinue).pv
            if ($pv -and $pv -ne "0.0.0.0") { return $true }
        } catch { }
    }
    return $false
}

function Get-LocalPortableDotnetDir([string]$Bits) {
    $sub = if ($Bits -eq "x86") { "CertiLab\dotnet-x86" } else { "CertiLab\dotnet" }
    return (Join-Path $env:LOCALAPPDATA $sub)
}

function Set-UserDotnetRoot([string]$Bits, [string]$DirPath) {
    $envName = if ($Bits -eq "x86") { "DOTNET_ROOT(x86)" } else { "DOTNET_ROOT" }
    [Environment]::SetEnvironmentVariable($envName, $DirPath, "User")
}

function Test-Net8DesktopPresent([string]$Bits) {
    $globalDir = if ($Bits -eq "x86") {
        "${env:ProgramFiles(x86)}\dotnet\shared\Microsoft.WindowsDesktop.App"
    } else {
        "$env:ProgramFiles\dotnet\shared\Microsoft.WindowsDesktop.App"
    }
    if ($globalDir -and (Test-Path -LiteralPath $globalDir)) {
        if (@(Get-ChildItem -LiteralPath $globalDir -Directory -Filter "8.*" -ErrorAction SilentlyContinue).Count -gt 0) {
            return $true
        }
    }

    $localRoot = Get-LocalPortableDotnetDir $Bits
    $localWd = Join-Path $localRoot "shared\Microsoft.WindowsDesktop.App"
    if (Test-Path -LiteralPath $localWd) {
        if (@(Get-ChildItem -LiteralPath $localWd -Directory -Filter "8.*" -ErrorAction SilentlyContinue).Count -gt 0) {
            try { Set-UserDotnetRoot $Bits $localRoot } catch { }
            return $true
        }
    }
    return $false
}

if ($NeedWebView2 -and -not (Test-WebView2Present)) {
    $wv2Exe = Join-Path $env:TEMP ("CertiLab_WebView2Setup_" + [Guid]::NewGuid().ToString("N").Substring(0, 8) + ".exe")
    try {
        Invoke-WebRequest -Uri "https://go.microsoft.com/fwlink/p/?LinkId=2124703" -OutFile $wv2Exe -UseBasicParsing -TimeoutSec 45
        if (Test-Path -LiteralPath $wv2Exe) {
            Start-Process -FilePath $wv2Exe -ArgumentList "/silent", "/install" -Wait -WindowStyle Hidden | Out-Null
        }
    } catch {
        # Fallback handled by CertiLab.iss if still missing
    } finally {
        if (Test-Path -LiteralPath $wv2Exe) {
            Remove-Item -LiteralPath $wv2Exe -Force -ErrorAction SilentlyContinue
        }
    }
}

$bits = if ($ExcelArch -eq "x86") { "x86" } else { "x64" }
if ($NeedNet8 -and -not (Test-Net8DesktopPresent $bits)) {
    try {
        $meta = Invoke-RestMethod -Uri "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/8.0/releases.json" -TimeoutSec 25
        $rel = $meta.releases | Select-Object -First 1
        if ($IsAdmin -and $rel) {
            $exePkg = $rel.windowsdesktop.files | Where-Object { $_.rid -eq "win-$bits" -and $_.name -like "*.exe" } | Select-Object -First 1
            if ($exePkg -and $exePkg.url) {
                $tmpExe = Join-Path $env:TEMP ("CertiLab_Net8Desktop_" + $bits + "_" + [Guid]::NewGuid().ToString("N").Substring(0, 6) + ".exe")
                try {
                    Invoke-WebRequest -Uri $exePkg.url -OutFile $tmpExe -UseBasicParsing -TimeoutSec 180
                    if (Test-Path -LiteralPath $tmpExe) {
                        Start-Process -FilePath $tmpExe -ArgumentList "/install", "/quiet", "/norestart" -Wait -WindowStyle Hidden | Out-Null
                    }
                } catch {
                } finally {
                    if (Test-Path -LiteralPath $tmpExe) {
                        Remove-Item -LiteralPath $tmpExe -Force -ErrorAction SilentlyContinue
                    }
                }
            }
        }

        if (-not (Test-Net8DesktopPresent $bits) -and $rel) {
            $dotnetLocal = Get-LocalPortableDotnetDir $bits
            New-Item -ItemType Directory -Force -Path $dotnetLocal | Out-Null
            $rtZip = $rel.runtime.files | Where-Object { $_.rid -eq "win-$bits" -and $_.name -like "*.zip" } | Select-Object -First 1
            $wdZip = $rel.windowsdesktop.files | Where-Object { $_.rid -eq "win-$bits" -and $_.name -like "*.zip" } | Select-Object -First 1
            foreach ($pkg in @($rtZip, $wdZip)) {
                if ($pkg -and $pkg.url) {
                    $tmpZip = Join-Path $env:TEMP ("CertiLab_" + [Guid]::NewGuid().ToString("N").Substring(0, 6) + "_" + $pkg.name)
                    try {
                        Invoke-WebRequest -Uri $pkg.url -OutFile $tmpZip -UseBasicParsing -TimeoutSec 180
                        Expand-Archive -LiteralPath $tmpZip -DestinationPath $dotnetLocal -Force
                    } finally {
                        if (Test-Path -LiteralPath $tmpZip) {
                            Remove-Item -LiteralPath $tmpZip -Force -ErrorAction SilentlyContinue
                        }
                    }
                }
            }
            Set-UserDotnetRoot $bits $dotnetLocal
        }
    } catch {
        # Best-effort online prerequisite bootstrap; self-contained Desktop app remains unaffected
    }
}

exit 0
