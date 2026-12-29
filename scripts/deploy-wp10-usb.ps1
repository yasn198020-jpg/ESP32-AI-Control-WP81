param(
    [switch]$SkipBuild,
    [switch]$SkipDeploy,
    [switch]$Publish,
    [string]$DeviceIp = '127.0.0.1'
)

$ErrorActionPreference = 'Stop'

$root = Split-Path $PSScriptRoot -Parent
$projectRoot = Join-Path $root 'src\ESP32AIControl.UWP'
$buildScript = Join-Path $PSScriptRoot 'build-wp10-debug.ps1'
$bundleDir = Join-Path $projectRoot 'BuildOutput'

$signTool = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.19041.0\x64\signtool.exe'
$deployTool = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.19041.0\x86\WinAppDeployCmd.exe'
$coreRuntime = 'C:\Program Files (x86)\Microsoft SDKs\Windows Kits\10\ExtensionSDKs\Microsoft.NET.CoreRuntime\1.1\AppX\arm\Microsoft.NET.CoreRuntime.1.1.appx'
$vcLibs = 'C:\Program Files (x86)\Microsoft SDKs\Windows Kits\10\ExtensionSDKs\Microsoft.VCLibs\14.0\Appx\Debug\ARM\Microsoft.VCLibs.arm.Debug.14.00.appx'

Write-Host ''
Write-Host '=== Windows 10 Mobile: ARM ===' -ForegroundColor Cyan

if (-not $SkipBuild) {
    if (-not (Test-Path -LiteralPath $buildScript)) { throw "Build script not found: $buildScript" }
    $powerShellExe = Join-Path $PSHOME 'powershell.exe'
    if (-not (Test-Path -LiteralPath $powerShellExe)) { throw "Windows PowerShell executable not found: $powerShellExe" }

    Write-Host ''
    Write-Host '[1/3] Building application in an isolated PowerShell process...' -ForegroundColor Cyan
    & $powerShellExe -NoProfile -ExecutionPolicy Bypass -File $buildScript
    $buildExitCode = $LASTEXITCODE
    if ($buildExitCode -ne 0) {
        throw "Build process failed with exit code $buildExitCode. Signing, publishing and deployment were stopped."
    }
}

if (-not (Test-Path -LiteralPath $bundleDir)) { throw "Bundle output directory not found: $bundleDir" }

# Only the full three-architecture bundle is eligible for deployment.
$bundleFiles = @(Get-ChildItem -LiteralPath $bundleDir -Filter 'ESP32AIControl.UWP_*_ARM_x86_x64_Debug.appxbundle' -File)
if ($bundleFiles.Count -eq 0) {
    throw "Three-architecture ARM/x86/x64 Debug bundle not found in $bundleDir."
}

if ($SkipBuild) {
    $bundleFile = $bundleFiles |
        Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -First 1
}
else {
    $buildReceipt = Join-Path $bundleDir 'last-successful-build.json'
    if (-not (Test-Path -LiteralPath $buildReceipt)) {
        throw 'Build receipt is missing. Deployment stopped.'
    }

    $receipt = Get-Content -LiteralPath $buildReceipt -Raw | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace([string]$receipt.bundle) -or
        [string]$receipt.bundle -notmatch '^ESP32AIControl\.UWP_(\d+\.\d+\.\d+\.\d+)_ARM_x86_x64_Debug\.appxbundle$') {
        throw 'Build receipt contains an invalid bundle name. Deployment stopped.'
    }

    $packageVersion = $Matches[1]
    if ([string]$receipt.version -ne $packageVersion) {
        throw 'Build receipt version does not match bundle name. Deployment stopped.'
    }

    $expectedHash = [string]$receipt.sha256
    if ($expectedHash -notmatch '^[0-9a-fA-F]{64}$') {
        throw 'Build receipt contains an invalid SHA-256 hash. Deployment stopped.'
    }

    $bundleFile = Get-Item -LiteralPath (Join-Path $bundleDir $receipt.bundle) -ErrorAction Stop
    $actualHash = (Get-FileHash -LiteralPath $bundleFile.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($actualHash -ne $expectedHash.ToLowerInvariant()) {
        throw 'Bundle SHA-256 does not match build receipt. Deployment stopped.'
    }
}

if (-not $packageVersion) {
    if ($bundleFile.Name -notmatch '^ESP32AIControl\.UWP_(\d+\.\d+\.\d+\.\d+)_ARM_x86_x64_Debug\.appxbundle$') {
        throw "Unexpected bundle name: $($bundleFile.Name)"
    }
    $packageVersion = $Matches[1]
}

$bundle = $bundleFile.FullName
Write-Host "Selected verified-format bundle: $bundle" -ForegroundColor Cyan
Write-Host "Package version: $packageVersion" -ForegroundColor Cyan

# Verify that the bundle really contains ARM, x86 and x64 application payloads.
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$expectedMachines = @{ ARM = 0x01C4; x86 = 0x014C; x64 = 0x8664 }
function Get-AppxExecutableMachine([string]$AppxPath) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($AppxPath)
    try {
        $entry = $zip.GetEntry('ESP32-AI-Control-UWP.exe')
        if (-not $entry) { throw "Executable ESP32-AI-Control-UWP.exe is missing from $AppxPath" }
        $input = $entry.Open()
        $memory = New-Object System.IO.MemoryStream
        try {
            $input.CopyTo($memory)
            $bytes = $memory.ToArray()
        }
        finally {
            $memory.Dispose()
            $input.Dispose()
        }
        if ($bytes.Length -lt 0x40) { throw "Executable is too small to contain a PE header: $AppxPath" }
        $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
        if ($peOffset -lt 0x40 -or $peOffset -gt ($bytes.Length - 6)) { throw "Invalid PE header offset in $AppxPath" }
        if ([BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x00004550) { throw "Invalid PE signature in $AppxPath" }
        return [int][BitConverter]::ToUInt16($bytes, $peOffset + 4)
    }
    finally { $zip.Dispose() }
}

$bundleZip = [System.IO.Compression.ZipFile]::OpenRead($bundle)
try {
    $manifestEntry = $bundleZip.GetEntry('AppxMetadata/AppxBundleManifest.xml')
    if (-not $manifestEntry) { throw 'Bundle manifest is missing.' }
    $reader = New-Object System.IO.StreamReader($manifestEntry.Open())
    try { [xml]$bundleManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }

    $bundlePackages = @($bundleManifest.SelectNodes("//*[local-name()='Package' and @Type='application']"))
    foreach ($architecture in @('ARM', 'x86', 'x64')) {
        $metadata = $bundlePackages |
            Where-Object { $_.GetAttribute('Architecture') -ieq $architecture } |
            Select-Object -First 1
        if (-not $metadata) { throw "Bundle metadata is missing architecture $architecture." }

        $embedded = $bundleZip.GetEntry($metadata.GetAttribute('FileName'))
        if (-not $embedded) { throw "Bundle payload is missing $($metadata.GetAttribute('FileName'))." }
        $tempAppx = Join-Path ([System.IO.Path]::GetTempPath()) ("wp10-verify-" + [guid]::NewGuid().ToString('N') + '.appx')
        $input = $embedded.Open()
        $output = [System.IO.File]::Open($tempAppx, [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write)
        try { $input.CopyTo($output) } finally { $output.Dispose(); $input.Dispose() }
        try {
            $machine = Get-AppxExecutableMachine $tempAppx
            if ($machine -ne $expectedMachines[$architecture]) {
                throw ("Bundle contains wrong {0} PE machine: expected 0x{1:X4}, found 0x{2:X4}" -f $architecture, $expectedMachines[$architecture], $machine)
            }
        }
        finally { Remove-Item -LiteralPath $tempAppx -Force -ErrorAction SilentlyContinue }
    }
}
finally { $bundleZip.Dispose() }
Write-Host 'Bundle architecture and executable checks passed (ARM, x86, x64).' -ForegroundColor Green

Write-Host ''
Write-Host '[2/3] Verifying bundle signature...' -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $signTool)) { throw "SignTool not found: $signTool" }
& $signTool verify /pa /v $bundle
if ($LASTEXITCODE -ne 0) { throw "Signature verification failed: exit code $LASTEXITCODE" }
Write-Host 'Bundle signature verified successfully.' -ForegroundColor Green

if ($Publish) {
    Write-Host ''
    Write-Host '=== Publishing OTA artifact ===' -ForegroundColor Cyan
    $git = Get-Command git.exe -ErrorAction SilentlyContinue
    if (-not $git) { throw 'Git executable was not found. Install Git for Windows and ensure git.exe is on PATH.' }
    $sha256 = (Get-FileHash -LiteralPath $bundle -Algorithm SHA256).Hash.ToLowerInvariant()
    $repoUrl = 'https://github.com/yasn198020-jpg/ESP32-AI-Control-Updates.git'
    $branchName = 'windows-10-mobile'
    $tempRoot = Join-Path ([System.IO.Path]::GetTempPath()) ('ESP32AIControl-OTA-' + [guid]::NewGuid().ToString('N'))
    try {
        & git.exe clone --depth 1 --branch $branchName $repoUrl $tempRoot
        if ($LASTEXITCODE -ne 0) { throw 'Failed to clone OTA repository. Check Git credentials and access.' }
        $targetBundle = Join-Path $tempRoot 'app.appxbundle'
        Copy-Item -LiteralPath $bundle -Destination $targetBundle -Force
        $versionPath = Join-Path $tempRoot 'version.json'
        if (-not (Test-Path $versionPath)) { throw 'OTA version.json not found in cloned repository.' }
        $manifest = Get-Content -LiteralPath $versionPath -Raw | ConvertFrom-Json
        $manifest.version = $packageVersion
        $manifest.package = 'app.appxbundle'
        $manifest.sha256 = $sha256
        $manifest.enabled = $true
        $manifest.releaseNotes = "Debug build $packageVersion (ARM/x86/x64) published; OTA updates are enabled."
        $manifest | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $versionPath -Encoding UTF8
        & git.exe -C $tempRoot add app.appxbundle version.json
        if ($LASTEXITCODE -ne 0) { throw 'git add failed.' }
        & git.exe -C $tempRoot commit -m "Publish Windows 10 Mobile package $packageVersion"
        if ($LASTEXITCODE -ne 0) { throw 'git commit failed.' }
        & git.exe -C $tempRoot push origin $branchName
        if ($LASTEXITCODE -ne 0) { throw 'git push failed. Package was committed locally but not published remotely.' }
        Write-Host "Published $packageVersion to OTA repository." -ForegroundColor Green
        Write-Host "SHA-256: $sha256" -ForegroundColor Green
        Write-Host 'OTA enabled: true.' -ForegroundColor Green
    }
    finally {
        if (Test-Path $tempRoot) { Remove-Item -LiteralPath $tempRoot -Recurse -Force -ErrorAction SilentlyContinue }
    }
}

if ($SkipDeploy) {
    $msg = if ($Publish) { 'Build, signing and publication completed. Deployment skipped.' } else { 'Build and signing completed. Deployment skipped.' }
    Write-Host ''
    Write-Host $msg -ForegroundColor Green
    Write-Host "Bundle: $bundle"
    exit 0
}

Write-Host ''
Write-Host '[3/3] Deploying to Lumia 830 via USB...' -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $deployTool)) { throw "WinAppDeployCmd not found: $deployTool" }
if (-not (Test-Path -LiteralPath $coreRuntime)) { throw "Dependency not found: $coreRuntime" }
if (-not (Test-Path -LiteralPath $vcLibs)) { throw "Dependency not found: $vcLibs" }
& $deployTool install -file $bundle -ip $DeviceIp -dependency $coreRuntime $vcLibs
if ($LASTEXITCODE -ne 0) { throw "Deployment failed: exit code $LASTEXITCODE" }
Write-Host ''
Write-Host 'SUCCESS: Application installed on Lumia 830.' -ForegroundColor Green
