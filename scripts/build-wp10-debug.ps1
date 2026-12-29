param(
    # Existing signing certificate. No new certificate is generated.
    [string]$CertificateThumbprint = "9A3E64A7F1078FBBCD17BC732AA59397BDFF49B6",
    # Optional PFX override for machines where the certificate is not in the Windows store.
    [string]$CertificatePath = "",
    [string]$CertificatePassword = ""
)

$ErrorActionPreference = 'Stop'
$project = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\ESP32AIControl.UWP\ESP32AIControl.UWP.csproj'))
$projectRoot = Split-Path $project
$msbuild = 'C:\Program Files (x86)\Microsoft Visual Studio\2017\Community\MSBuild\15.0\Bin\MSBuild.exe'
$programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
$sdkBin = Join-Path $programFilesX86 'Windows Kits\10\bin'

if (-not (Test-Path -LiteralPath $msbuild)) { throw "VS2017 MSBuild not found: $msbuild" }
if (-not (Test-Path -LiteralPath $project)) { throw "UWP project not found: $project" }
if (-not (Test-Path -LiteralPath $sdkBin)) { throw "Windows 10 SDK tools not found: $sdkBin" }

$makeAppx = Get-ChildItem -LiteralPath $sdkBin -Filter MakeAppx.exe -Recurse -File |
    Where-Object { $_.FullName -match '\\x64\\MakeAppx\.exe$' } |
    Sort-Object FullName -Descending | Select-Object -First 1
if (-not $makeAppx) { throw 'MakeAppx.exe (x64) was not found in the Windows 10 SDK.' }

$manifestPath = Join-Path $projectRoot 'Package.appxmanifest'
[xml]$manifestXml = Get-Content -LiteralPath $manifestPath
$knownVersions = @([version]$manifestXml.Package.Identity.Version)
$packagesRoot = Join-Path $projectRoot 'AppPackages'
$dist = Join-Path $projectRoot 'BuildOutput'
$buildReceipt = Join-Path $dist 'last-successful-build.json'
if (Test-Path -LiteralPath $buildReceipt) { Remove-Item -LiteralPath $buildReceipt -Force }

if (Test-Path -LiteralPath $packagesRoot) {
    Get-ChildItem -LiteralPath $packagesRoot -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.Name -match '^ESP32AIControl\.UWP_(\d+\.\d+\.\d+\.\d+)_Debug_Test$') {
            $script:knownVersions += [version]$Matches[1]
        }
    }
}
if (Test-Path -LiteralPath $dist) {
    Get-ChildItem -LiteralPath $dist -File -Filter 'ESP32AIControl.UWP_*.appxbundle' -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.Name -match '^ESP32AIControl\.UWP_(\d+\.\d+\.\d+\.\d+)_.*_Debug\.appxbundle$') {
            $script:knownVersions += [version]$Matches[1]
        }
    }
}
$latestVersion = $knownVersions | Sort-Object -Descending | Select-Object -First 1
if ($latestVersion.Revision -ge 65535) { throw "Package revision limit reached for $latestVersion." }
$nextVersion = '{0}.{1}.{2}.{3}' -f $latestVersion.Major, $latestVersion.Minor, $latestVersion.Build, ($latestVersion.Revision + 1)
Write-Host "Package version: $nextVersion" -ForegroundColor Cyan

# Reserve version-specific output names and remove only stale artifacts for this exact version.
$bundleName = 'ESP32AIControl.UWP_{0}_ARM_x86_x64_Debug.appxbundle' -f $nextVersion
$destination = Join-Path $dist $bundleName
$versionedArmCompatibleBundle = Join-Path $dist ("ESP32AIControl.UWP_{0}_ARM_x86_Debug.appxbundle" -f $nextVersion)
foreach ($staleOutput in @($destination, $versionedArmCompatibleBundle)) {
    if (Test-Path -LiteralPath $staleOutput) {
        Remove-Item -LiteralPath $staleOutput -Force
    }
}

$expectedMachines = @{ ARM = 0x01C4; x86 = 0x014C; x64 = 0x8664 }
function Get-AppxExecutableMachine([string]$AppxPath) {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($AppxPath)
    try {
        $entry = $zip.GetEntry('ESP32-AI-Control-UWP.exe')
        if (-not $entry) { throw "Executable ESP32-AI-Control-UWP.exe is missing from $AppxPath" }
        $entryStream = $entry.Open()
        $memory = New-Object System.IO.MemoryStream
        try {
            $entryStream.CopyTo($memory)
            $bytes = $memory.ToArray()
        }
        finally {
            $memory.Dispose()
            $entryStream.Dispose()
        }
        if ($bytes.Length -lt 0x40) { throw "Executable is too small to contain a PE header: $AppxPath" }
        $peOffset = [BitConverter]::ToInt32($bytes, 0x3C)
        if ($peOffset -lt 0x40 -or $peOffset -gt ($bytes.Length - 6)) { throw "Invalid PE header offset in $AppxPath" }
        if ([BitConverter]::ToUInt32($bytes, $peOffset) -ne 0x00004550) { throw "Invalid PE signature in $AppxPath" }
        return [int][BitConverter]::ToUInt16($bytes, $peOffset + 4)
    }
    finally { $zip.Dispose() }
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$originalManifestBytes = [System.IO.File]::ReadAllBytes($manifestPath)
$manifestDoc = New-Object System.Xml.XmlDocument
$manifestDoc.PreserveWhitespace = $true
$manifestDoc.Load($manifestPath)
$identityNode = $manifestDoc.SelectSingleNode("/*[local-name()='Package']/*[local-name()='Identity']")
if ($null -eq $identityNode) { throw "Could not locate Package/Identity in $manifestPath" }
$identityNode.SetAttribute('Version', $nextVersion)

$stagingRoot = Join-Path $projectRoot ("obj\MultiArchDebug_" + $nextVersion)
$packageStaging = Join-Path $stagingRoot 'Packages'
if (Test-Path -LiteralPath $stagingRoot) { Remove-Item -LiteralPath $stagingRoot -Recurse -Force }
New-Item -ItemType Directory -Path $packageStaging -Force | Out-Null

try {
    $manifestDoc.Save($manifestPath)
    Write-Host "Building separate ARM, x86 and x64 application packages..." -ForegroundColor Cyan

    foreach ($architecture in @('ARM', 'x86', 'x64')) {
        $architectureOutput = Join-Path $stagingRoot ("Build_" + $architecture)
        New-Item -ItemType Directory -Path $architectureOutput -Force | Out-Null
        $appxOutput = Join-Path $architectureOutput 'Appx\'
        New-Item -ItemType Directory -Path $appxOutput -Force | Out-Null

        Write-Host "=== Compile and package $architecture ===" -ForegroundColor Cyan
        $msbuildArgs = @(
            $project, '/restore', '/t:Build',
            '/p:Configuration=Debug',
            "/p:Platform=$architecture",
            "/p:PlatformTarget=$architecture",
            '/p:VisualStudioVersion=15.0',
            '/p:TargetPlatformVersion=10.0.15063.0',
            '/p:AppxBundle=Never',
            "/p:AppxPackageDir=$appxOutput",
            '/p:AppxPackageSigningEnabled=false',
            '/p:AppxAutoIncrementPackageRevision=false',
            '/v:minimal'
        )
        & $msbuild @msbuildArgs
        if ($LASTEXITCODE -ne 0) { throw "MSBuild $architecture failed with exit code $LASTEXITCODE" }

        $appx = Get-ChildItem -LiteralPath $appxOutput -Filter '*.appx' -File -Recurse |
            Where-Object { $_.Name -notmatch '\.resources\.appx$' } |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if (-not $appx) { throw "MSBuild did not produce an APPX for $architecture in $appxOutput" }

        $machine = Get-AppxExecutableMachine $appx.FullName
        if ($machine -ne $expectedMachines[$architecture]) {
            throw ("Wrong executable architecture in {0}: expected 0x{1:X4}, found 0x{2:X4}" -f $architecture, $expectedMachines[$architecture], $machine)
        }
        Write-Host ("Verified {0} executable PE machine: 0x{1:X4}" -f $architecture, $machine) -ForegroundColor Green

        $packageName = "ESP32AIControl.UWP_$($nextVersion)_$($architecture)_Debug.appx"
        Copy-Item -LiteralPath $appx.FullName -Destination (Join-Path $packageStaging $packageName) -Force
    }

    $bundlePath = Join-Path $stagingRoot $bundleName
    & $makeAppx.FullName bundle /d $packageStaging /p $bundlePath /bv $nextVersion
    if ($LASTEXITCODE -ne 0) { throw "MakeAppx bundle failed with exit code $LASTEXITCODE" }
}
finally {
    [System.IO.File]::WriteAllBytes($manifestPath, $originalManifestBytes)
    Write-Host 'Original Package.appxmanifest restored byte-for-byte.' -ForegroundColor DarkGray
}

$bundleZip = [System.IO.Compression.ZipFile]::OpenRead($bundlePath)
try {
    $manifestEntry = $bundleZip.GetEntry('AppxMetadata/AppxBundleManifest.xml')
    if (-not $manifestEntry) { throw 'Bundle manifest is missing.' }
    $reader = New-Object System.IO.StreamReader($manifestEntry.Open())
    try { [xml]$bundleManifest = $reader.ReadToEnd() } finally { $reader.Dispose() }

    $bundlePackages = @($bundleManifest.SelectNodes("//*[local-name()='Package' and @Type='application']"))
    foreach ($architecture in @('ARM', 'x86', 'x64')) {
        $metadata = $bundlePackages | Where-Object { $_.GetAttribute('Architecture') -ieq $architecture } | Select-Object -First 1
        if (-not $metadata) { throw "Bundle metadata is missing architecture $architecture." }
        $embedded = $bundleZip.GetEntry($metadata.GetAttribute('FileName'))
        if (-not $embedded) { throw "Bundle payload is missing $($metadata.GetAttribute('FileName'))." }
        $tempAppx = Join-Path $stagingRoot ("verify-$architecture.appx")
        $input = $embedded.Open()
        $output = [System.IO.File]::Open($tempAppx, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write)
        try { $input.CopyTo($output) } finally { $output.Dispose(); $input.Dispose() }
        try {
            $actualMachine = Get-AppxExecutableMachine $tempAppx
            if ($actualMachine -ne $expectedMachines[$architecture]) {
                throw ("Bundle contains wrong {0} PE machine: expected 0x{1:X4}, found 0x{2:X4}" -f $architecture, $expectedMachines[$architecture], $actualMachine)
            }
        }
        finally { Remove-Item -LiteralPath $tempAppx -Force -ErrorAction SilentlyContinue }
    }
}
finally { $bundleZip.Dispose() }

New-Item -ItemType Directory -Path $dist -Force | Out-Null
Copy-Item -LiteralPath $bundlePath -Destination $destination -Force

# Sign with the already-installed certificate from the Windows certificate store.
# A PFX can still be supplied explicitly for a separate build machine.
$signTool = Get-ChildItem -LiteralPath $sdkBin -Filter SignTool.exe -Recurse -File |
    Where-Object { $_.FullName -match '\\x64\\SignTool\.exe$' } |
    Sort-Object FullName -Descending | Select-Object -First 1
if (-not $signTool) { throw 'SignTool.exe (x64) not found in Windows SDK.' }

$certificateOutput = Join-Path $dist 'ESP32AIControl.cer'
if ($CertificatePath) {
    if (-not (Test-Path -LiteralPath $CertificatePath)) { throw "Certificate file not found: $CertificatePath" }
    $signArgs = @('sign','/fd','SHA256','/f',$CertificatePath)
    if ($CertificatePassword) { $signArgs += @('/p',$CertificatePassword) }
    $signArgs += $destination
    & $signTool.FullName @signArgs
    if ($LASTEXITCODE -ne 0) { throw "SignTool failed with exit code $LASTEXITCODE" }

    $pfxCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new(
        $CertificatePath, $CertificatePassword,
        [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable
    )
    try {
        [xml]$pfxManifest = Get-Content -LiteralPath $manifestPath
        $expectedPublisher = [string]$pfxManifest.Package.Identity.Publisher
        if ($pfxCertificate.Subject -ne $expectedPublisher) {
            throw "PFX certificate subject '$($pfxCertificate.Subject)' does not match package Publisher '$expectedPublisher'."
        }
        [System.IO.File]::WriteAllBytes($certificateOutput, $pfxCertificate.Export(
            [System.Security.Cryptography.X509Certificates.X509ContentType]::Cert
        ))
    }
    finally { $pfxCertificate.Dispose() }
}
else {
    $thumb = ($CertificateThumbprint -replace '\s','').ToUpperInvariant()
    if ([string]::IsNullOrWhiteSpace($thumb)) { throw 'CertificateThumbprint is empty.' }

    $signingCertificate = $null
    $signingStore = $null
    foreach ($store in @('Cert:\CurrentUser\My','Cert:\LocalMachine\My')) {
        $candidate = Get-ChildItem -Path $store -ErrorAction SilentlyContinue |
            Where-Object { $_.Thumbprint -eq $thumb } |
            Select-Object -First 1
        if ($candidate) {
            $signingCertificate = $candidate
            $signingStore = $store
            break
        }
    }

    if (-not $signingCertificate) {
        throw "Signing certificate $thumb was not found in CurrentUser\My or LocalMachine\My. Import the existing certificate with its private key; do not create a new one."
    }
    if (-not $signingCertificate.HasPrivateKey) {
        throw "Certificate $thumb was found, but it has no private key. Import the existing PFX into the Personal store."
    }
    if ($signingCertificate.NotAfter -le (Get-Date)) {
        throw "Signing certificate $thumb expired on $($signingCertificate.NotAfter)."
    }

    [xml]$currentManifest = Get-Content -LiteralPath $manifestPath
    $publisher = [string]$currentManifest.Package.Identity.Publisher
    if ($signingCertificate.Subject -ne $publisher) {
        throw "Certificate subject '$($signingCertificate.Subject)' does not match package Publisher '$publisher'."
    }

    $signArgs = @('sign','/fd','SHA256','/sha1',$thumb,'/s','My')
    if ($signingStore -eq 'Cert:\LocalMachine\My') { $signArgs += '/sm' }
    $signArgs += $destination
    & $signTool.FullName @signArgs
    if ($LASTEXITCODE -ne 0) { throw "SignTool failed with exit code $LASTEXITCODE" }

    [System.IO.File]::WriteAllBytes($certificateOutput, $signingCertificate.Export(
        [System.Security.Cryptography.X509Certificates.X509ContentType]::Cert
    ))
}

# Trust the public part of this signing certificate for the current Windows user.
# This avoids repeating the publisher-certificate prompt on this build PC.
$publicCertificate = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($certificateOutput)
$trustedPeople = [System.Security.Cryptography.X509Certificates.X509Store]::new(
    [System.Security.Cryptography.X509Certificates.StoreName]::TrustedPeople,
    [System.Security.Cryptography.X509Certificates.StoreLocation]::CurrentUser
)
try {
    $trustedPeople.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    $alreadyTrusted = $trustedPeople.Certificates |
        Where-Object { $_.Thumbprint -eq $publicCertificate.Thumbprint } |
        Select-Object -First 1
    if (-not $alreadyTrusted) {
        $trustedPeople.Add($publicCertificate)
        Write-Host "Publisher certificate added to CurrentUser\\TrustedPeople." -ForegroundColor Green
    }
    else {
        Write-Host "Publisher certificate is already trusted for the current Windows user." -ForegroundColor DarkGray
    }
}
finally {
    $trustedPeople.Close()
    $publicCertificate.Dispose()
}

# Verify the signature before publishing any compatibility copies.
& $signTool.FullName verify /pa /v $destination
if ($LASTEXITCODE -ne 0) { throw "Signature verification failed with exit code $LASTEXITCODE" }
Write-Host "Bundle signature verified." -ForegroundColor Green
Write-Host "Public certificate exported for device trust: $certificateOutput" -ForegroundColor Green

Copy-Item -LiteralPath $destination -Destination $versionedArmCompatibleBundle -Force
$legacyBundle = Join-Path $dist 'ESP32AIControl.UWP_1.0.0.0_ARM_x86_Debug.appxbundle'
Copy-Item -LiteralPath $destination -Destination $legacyBundle -Force

Write-Host ''
Write-Host 'Build succeeded: independently compiled ARM, x86 and x64 packages verified.' -ForegroundColor Green
Write-Host "Multi-architecture bundle: $destination" -ForegroundColor Green
Write-Host "Lumia-compatible bundle: $versionedArmCompatibleBundle" -ForegroundColor Green
$receipt = [ordered]@{
    version = [string]$nextVersion
    bundle = [System.IO.Path]::GetFileName($destination)
    sha256 = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    completedUtc = [DateTime]::UtcNow.ToString('o')
}
$receipt | ConvertTo-Json -Depth 4 |
    Set-Content -LiteralPath $buildReceipt -Encoding UTF8
Write-Host "Successful build receipt: $buildReceipt" -ForegroundColor Green
