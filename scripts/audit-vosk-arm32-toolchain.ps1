[CmdletBinding()]
param(
    [string]$ProjectRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$SdkVersion = "10.0.15063.0"
)
$ErrorActionPreference = "Continue"
Write-Host "=== Vosk / Windows 10 Mobile ARM32 toolchain audit ===" -ForegroundColor Cyan
Write-Host "Project: $ProjectRoot"
Write-Host "Target: Windows 10 Mobile UWP / ARM32 / SDK $SdkVersion"
Write-Host ""

$vswhereCandidates = @(
    "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe",
    "$env:ProgramFiles\Microsoft Visual Studio\Installer\vswhere.exe"
)
$vswhere = $vswhereCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
$installations = @()
if ($vswhere) {
    $raw = & $vswhere -all -products '*' -format json 2>$null
    if ($raw) { try { $installations = @($raw | ConvertFrom-Json) } catch {} }
} else { Write-Warning "vswhere.exe not found." }

$armCompilers = @()
foreach ($vs in $installations) {
    $root = $vs.installationPath
    Write-Host ("Visual Studio: {0} ({1})" -f $vs.displayName, $vs.installationVersion)
    Write-Host ("  Path: {0}" -f $root)
    $vcRoot = Join-Path $root "VC\Tools\MSVC"
    if (Test-Path $vcRoot) {
        foreach ($toolset in Get-ChildItem $vcRoot -Directory -ErrorAction SilentlyContinue) {
            foreach ($hostArch in @("Hostx86", "Hostx64")) {
                $candidate = Join-Path $toolset.FullName ("bin\{0}\arm\cl.exe" -f $hostArch)
                if (Test-Path $candidate) { $armCompilers += $candidate }
            }
        }
    }
    $legacy = Join-Path $root "VC\bin\arm\cl.exe"
    if (Test-Path $legacy) { $armCompilers += $legacy }
}
$armCompilers = @($armCompilers | Select-Object -Unique)
if ($armCompilers.Count -gt 0) {
    Write-Host ""
    Write-Host "ARM32 C++ compiler candidates:" -ForegroundColor Green
    $armCompilers | ForEach-Object { Write-Host "  $_" }
} else { Write-Warning "No MSVC ARM32 compiler (cl.exe) found. Install VS2017 C++ ARM/UWP build tools." }

$sdkRoots = @("${env:ProgramFiles(x86)}\Windows Kits\10", "$env:ProgramFiles\Windows Kits\10") | Where-Object { Test-Path $_ }
$sdkFound = $false
foreach ($sdkRoot in $sdkRoots) {
    $include = Join-Path $sdkRoot "Include\$SdkVersion"
    $lib = Join-Path $sdkRoot "Lib\$SdkVersion"
    Write-Host ""
    Write-Host "Windows SDK root: $sdkRoot"
    foreach ($path in @((Join-Path $include "um\arm"), (Join-Path $include "shared"), (Join-Path $lib "um\arm"), (Join-Path $lib "ucrt\arm"))) {
        $exists = Test-Path $path
        if ($exists) { $sdkFound = $true }
        $status = if ($exists) { "FOUND" } else { "MISSING" }
        Write-Host ("  {0}: {1}" -f $status, $path)
    }
}
if (-not $sdkFound) { Write-Warning "ARM SDK headers/libraries for $SdkVersion were not fully found." }

$project = Join-Path $ProjectRoot "src\ESP32AIControl.UWP\ESP32AIControl.UWP.csproj"
if (Test-Path $project) {
    [xml]$xml = Get-Content $project
    $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $ns.AddNamespace("m", "http://schemas.microsoft.com/developer/msbuild/2003")
    $target = $xml.SelectSingleNode("//m:TargetPlatformVersion", $ns)
    $min = $xml.SelectSingleNode("//m:TargetPlatformMinVersion", $ns)
    Write-Host ""
    Write-Host "UWP project:"
    Write-Host ("  Target SDK: {0}" -f $target.InnerText)
    Write-Host ("  Minimum SDK: {0}" -f $min.InnerText)
} else { Write-Warning "UWP project file not found at $project" }

Write-Host ""
Write-Host "Important:"
Write-Host "  - Read-only audit; it does not install tools or change project files."
Write-Host "  - An ARM32 compiler alone does NOT prove Kaldi/Vosk is UWP-compatible."
Write-Host "  - Do not package Linux ARM .so or Windows x86 DLL files for the phone."
Write-Host ""
Write-Host "Audit complete."
