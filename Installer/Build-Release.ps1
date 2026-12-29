param(
    [switch]$SelfContained = $true,
    [switch]$NoRestore = $false,
    [switch]$Clean = $true,
    [string]$Version = "",
    [switch]$AllowUnsignedDevelopmentBuild = $false,
    [switch]$RequireSigning = $false,
    [string]$SignCertThumbprint = $env:MINDTRACK_SIGN_CERT_THUMBPRINT,
    [string]$SignPfxPath = $env:MINDTRACK_SIGN_PFX_PATH,
    [string]$SignPfxPassword = $env:MINDTRACK_SIGN_PFX_PASSWORD,
    [string]$ExpectedSignerThumbprint = $env:MINDTRACK_SIGN_EXPECTED_THUMBPRINT,
    [string]$ExpectedSignerSubject = $env:MINDTRACK_SIGN_EXPECTED_SUBJECT,
    [string]$TimestampUrl = "https://timestamp.digicert.com",
    [string]$OutputDir = "",
    [switch]$SkipTests = $false
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $root "Directory.Build.props"
$slnPath = Join-Path $root "MindTrack.sln"
$outputRoot = if ([string]::IsNullOrWhiteSpace($OutputDir)) { Join-Path $PSScriptRoot "Output" } else { $OutputDir.Trim() }

# 1. Resolve and validate single source-of-truth SemVer
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$propsXml = Get-Content $propsPath
    $verNode = $propsXml.SelectSingleNode("//MindTrackVersion")
    $Version = if ($verNode -ne $null) { $verNode.InnerText } else { "0.1.0" }
}
$Version = $Version.Trim()
if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?$') {
    throw "Invalid semantic version '$Version'. Expected Major.Minor.Patch[-prerelease]."
}
$expectedFileVersion = "$($Matches[1]).$($Matches[2]).$($Matches[3]).0"

function Find-SignTool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $kitsRoot = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
    if (Test-Path $kitsRoot) {
        $allTools = Get-ChildItem -Path $kitsRoot -Recurse -Filter "signtool.exe" -ErrorAction SilentlyContinue
        $preferred = $allTools | Where-Object { $_.FullName -match "\\x64\\signtool\.exe$" } | Sort-Object FullName -Descending | Select-Object -First 1
        if (-not $preferred) {
            $preferred = $allTools | Where-Object { $_.FullName -match "\\x86\\signtool\.exe$" } | Sort-Object FullName -Descending | Select-Object -First 1
        }
        if ($preferred) { return $preferred.FullName }
    }
    return $null
}

function Normalize-Thumbprint([string]$thumb) {
    if ([string]::IsNullOrWhiteSpace($thumb)) { return "" }
    return ($thumb -replace '\s+', '').ToUpperInvariant()
}

$hasCertConfig = (-not [string]::IsNullOrWhiteSpace($SignCertThumbprint)) -or (-not [string]::IsNullOrWhiteSpace($SignPfxPath))
# Production signing is mandatory unless explicitly running an unsigned development build without credentials.
# Passing -RequireSigning always enforces signing even if -AllowUnsignedDevelopmentBuild was also specified.
$mustSign = (-not $AllowUnsignedDevelopmentBuild) -or $RequireSigning -or $hasCertConfig

$resolvedThumbprint = ""
$resolvedSubject = ""
$signtoolPath = $null

if ($mustSign) {
    if (-not $hasCertConfig) {
        throw "Production code signing is required (-RequireSigning by default). Configure MINDTRACK_SIGN_CERT_THUMBPRINT or MINDTRACK_SIGN_PFX_PATH, or pass -AllowUnsignedDevelopmentBuild explicitly for local unsigned testing."
    }

    $signtoolPath = Find-SignTool
    if ([string]::IsNullOrWhiteSpace($signtoolPath)) {
        throw "Production code signing is required, but signtool.exe was not found on this machine. Install Windows SDK Signing Tools."
    }

    if (-not [string]::IsNullOrWhiteSpace($SignPfxPath)) {
        $SignPfxPath = $SignPfxPath.Trim()
        if (-not (Test-Path -LiteralPath $SignPfxPath -PathType Leaf)) {
            throw "Signing PFX certificate file was not found or is inaccessible: $SignPfxPath"
        }
        $pfxCert = $null
        try {
            $pfxCert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(
                $SignPfxPath,
                $SignPfxPassword,
                [System.Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable
            )
            if (-not $pfxCert.HasPrivateKey) {
                throw "Signing PFX certificate does not contain a private key: $($pfxCert.Thumbprint)"
            }
            $nowUtc = [DateTime]::UtcNow
            if ($pfxCert.NotAfter.ToUniversalTime() -le $nowUtc -or $pfxCert.NotBefore.ToUniversalTime() -gt $nowUtc) {
                throw "Signing PFX certificate is expired or not yet valid (valid $($pfxCert.NotBefore.ToString('u')) .. $($pfxCert.NotAfter.ToString('u')))."
            }
            $resolvedThumbprint = Normalize-Thumbprint $pfxCert.Thumbprint
            $resolvedSubject = $pfxCert.Subject
        } catch [System.Security.Cryptography.CryptographicException] {
            throw "Unable to load signing PFX certificate (invalid format, wrong password, or inaccessible file): $($_.Exception.Message)"
        } finally {
            if ($pfxCert -ne $null) { $pfxCert.Dispose() }
        }
    } else {
        $cleanThumb = Normalize-Thumbprint $SignCertThumbprint
        if ($cleanThumb -notmatch '^([0-9A-F]{40}|[0-9A-F]{64})$') {
            throw "Invalid SignCertThumbprint format. Expected SHA-1 (40 hex) or SHA-256 (64 hex) certificate thumbprint."
        }
        $storeCert = Get-ChildItem -Path "Cert:\CurrentUser\My\$cleanThumb", "Cert:\LocalMachine\My\$cleanThumb" -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($storeCert -eq $null) {
            throw "Signing certificate with thumbprint '$cleanThumb' was not found in CurrentUser\My or LocalMachine\My."
        }
        if (-not $storeCert.HasPrivateKey) {
            throw "Signing certificate '$cleanThumb' exists in store but has no accessible private key."
        }
        $nowUtc = [DateTime]::UtcNow
        if ($storeCert.NotAfter.ToUniversalTime() -le $nowUtc -or $storeCert.NotBefore.ToUniversalTime() -gt $nowUtc) {
            throw "Signing certificate '$cleanThumb' is expired or not yet valid."
        }
        $resolvedThumbprint = Normalize-Thumbprint $storeCert.Thumbprint
        $resolvedSubject = $storeCert.Subject
    }

    if (-not [string]::IsNullOrWhiteSpace($ExpectedSignerThumbprint)) {
        $normExpected = Normalize-Thumbprint $ExpectedSignerThumbprint
        if ($resolvedThumbprint -ne $normExpected) {
            throw "Configured certificate thumbprint '$resolvedThumbprint' does not match ExpectedSignerThumbprint '$normExpected'."
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($ExpectedSignerSubject)) {
        if ($resolvedSubject -notlike "*$ExpectedSignerSubject*") {
            throw "Configured certificate subject '$resolvedSubject' does not match ExpectedSignerSubject '$ExpectedSignerSubject'."
        }
    }
}

$isUnsignedDev = -not $mustSign
$artifactSuffix = if ($isUnsignedDev) { "-UNSIGNED-DEV" } else { "" }

$portableDir = Join-Path $outputRoot "Portable\TYME"
$zipPath = Join-Path $outputRoot "TYME-v$Version-win-x64-portable$artifactSuffix.zip"
$setupPath = Join-Path $outputRoot "TYME-Setup-$Version-x64$artifactSuffix.exe"
$manifestOutPath = Join-Path $outputRoot "TYME-v$Version$artifactSuffix-manifest.json"
$sha256OutPath = Join-Path $outputRoot "TYME-v$Version$artifactSuffix-SHA256SUMS.txt"

$channelLabel = if ($isUnsignedDev) { "DEVELOPMENT-UNSIGNED" } else { "PRODUCTION-SIGNED" }
Write-Host "=== TYME Release Pipeline v$Version [$channelLabel] (FileVersion=$expectedFileVersion) ==="

Write-Host "Stopping any running TYME processes..."
$runningProcs = Get-Process MindTrack, MindTrack.NativeHost -ErrorAction SilentlyContinue
if ($runningProcs) {
    $runningProcs | Stop-Process -Force -ErrorAction SilentlyContinue
    $runningProcs | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 300
}

# 2. Clean staging outputs
if ($Clean) {
    if (Test-Path $portableDir) {
        try {
            Remove-Item -Recurse -Force $portableDir -ErrorAction Stop
        } catch {
            throw "Cannot clean '$portableDir' because files are locked (an instance of TYME or MindTrack.NativeHost may still be running from that directory). Close TYME completely (including the system tray) and retry. Details: $($_.Exception.Message)"
        }
    }
    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    if (Test-Path $setupPath) { Remove-Item -Force $setupPath }
    if (Test-Path $manifestOutPath) { Remove-Item -Force $manifestOutPath }
    if (Test-Path $sha256OutPath) { Remove-Item -Force $sha256OutPath }
}
New-Item -ItemType Directory -Force -Path $portableDir | Out-Null

[string[]]$commonProps = @("--disable-build-servers", "-m:1", "-p:Version=$Version")

# 3. Restore (when enabled)
if (-not $NoRestore) {
    Write-Host "Restoring NuGet packages..."
    dotnet restore $slnPath --disable-build-servers -m:1
    if ($LASTEXITCODE -ne 0) { throw "NuGet restore failed." }
}

# 4. Build Release & run automated tests
Write-Host "Building solution in Release mode..."
[string[]]$buildArgs = @("build", $slnPath, "-c", "Release")
if ($NoRestore) { $buildArgs += "--no-restore" }
$buildArgs += $commonProps
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw "Release build failed." }

if (-not $SkipTests) {
    Write-Host "Running automated tests (Release)..."
    [string[]]$testArgs = @("test", (Join-Path $root "MindTrack.Tests\MindTrack.Tests.csproj"), "-c", "Release", "--no-build") + $commonProps
    & dotnet @testArgs
    if ($LASTEXITCODE -ne 0) { throw "Automated tests failed." }
}

# 5. Publish Desktop App and Native Host cleanly into $portableDir without duplicate builds
$scFlag = if ($SelfContained) { "true" } else { "false" }
[string[]]$ridArgs = @("-r", "win-x64", "--self-contained", $scFlag)

Write-Host "Publishing MindTrack.App (self-contained=$scFlag)..."
dotnet publish (Join-Path $root "MindTrack.App\MindTrack.App.csproj") `
    -c Release @ridArgs `
    -o $portableDir `
    --no-restore -p:SkipNativeHostPublish=true @commonProps
if ($LASTEXITCODE -ne 0) { throw "Publish MindTrack.App failed." }

Write-Host "Publishing MindTrack.NativeHost (self-contained=$scFlag)..."
dotnet publish (Join-Path $root "MindTrack.NativeHost\MindTrack.NativeHost.csproj") `
    -c Release @ridArgs `
    -o $portableDir `
    --no-restore @commonProps
if ($LASTEXITCODE -ne 0) { throw "Publish MindTrack.NativeHost failed." }

$runtimesDir = Join-Path $portableDir "runtimes"
if (Test-Path $runtimesDir) {
    Get-ChildItem -Path $runtimesDir -Directory | Where-Object { $_.Name -ne "win-x64" } | Remove-Item -Recurse -Force
}

Get-ChildItem -Path $portableDir -Recurse -Filter "*.pdb" -File | Remove-Item -Force

# 6. Copy Browser Extension and Release Documentation
Write-Host "Copying Browser Extension and Release Documentation..."
$extDest = Join-Path $portableDir "MindTrack.BrowserExtension"
Copy-Item -Recurse -Force (Join-Path $root "MindTrack.BrowserExtension") $extDest
Copy-Item -Force (Join-Path $root "LICENSE") $portableDir
Copy-Item -Force (Join-Path $root "PRIVACY.md") $portableDir
Copy-Item -Force (Join-Path $root "CHANGELOG.md") $portableDir
Copy-Item -Force (Join-Path $root "README.md") $portableDir

# 7. Validate required files, extension manifest, and consistent binary versions
$requiredRelative = @(
    "MindTrack.exe",
    "MindTrack.dll",
    "MindTrack.NativeHost.exe",
    "MindTrack.NativeHost.dll",
    "MindTrack.NativeHost.deps.json",
    "MindTrack.NativeHost.runtimeconfig.json",
    "LICENSE",
    "PRIVACY.md",
    "CHANGELOG.md",
    "README.md",
    "MindTrack.BrowserExtension\manifest.json",
    "MindTrack.BrowserExtension\background.js"
)
foreach ($rel in $requiredRelative) {
    $full = Join-Path $portableDir $rel
    if (-not (Test-Path $full)) {
        throw "Required release artifact missing: $rel"
    }
}

foreach ($nativeDll in @("e_sqlite3.dll", "libSkiaSharp.dll", "libHarfBuzzSharp.dll")) {
    $atRoot = Join-Path $portableDir $nativeDll
    $atRid = Join-Path $portableDir "runtimes\win-x64\native\$nativeDll"
    if (-not ((Test-Path $atRoot) -or (Test-Path $atRid))) {
        throw "Required native release artifact missing: $nativeDll (checked root and runtimes\win-x64\native)."
    }
}

$extManifest = Get-Content (Join-Path $portableDir "MindTrack.BrowserExtension\manifest.json") -Raw | ConvertFrom-Json
if ($extManifest.manifest_version -ne 3) {
    throw "Browser extension manifest_version must be 3."
}

$firstPartyBinaries = @(
    "MindTrack.exe",
    "MindTrack.dll",
    "MindTrack.Core.dll",
    "MindTrack.Data.dll",
    "MindTrack.Tracking.dll",
    "MindTrack.Intelligence.dll",
    "MindTrack.NativeHost.exe",
    "MindTrack.NativeHost.dll"
)

foreach ($binRel in $firstPartyBinaries) {
    $binFull = Join-Path $portableDir $binRel
    if (-not (Test-Path $binFull)) {
        throw "Required first-party binary missing: $binRel"
    }
    $vi = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($binFull)
    if ($vi.FileVersion -ne $expectedFileVersion) {
        throw "Version mismatch in ${binRel}: expected FileVersion '$expectedFileVersion', found '$($vi.FileVersion)'."
    }
    if (-not ($vi.ProductVersion -eq $Version -or $vi.ProductVersion.StartsWith("$Version+"))) {
        throw "ProductVersion mismatch in ${binRel}: expected '$Version', found '$($vi.ProductVersion)'."
    }
}
Write-Host "Validated all required release files and binary versions ($Version / $expectedFileVersion)."

# 8. Authenticode Code Signing & Identity Verification
$signedArtifacts = @()
$signingMode = if ($isUnsignedDev) { "unsigned-development" } else { "production-signed" }
$buildChannel = if ($isUnsignedDev) { "development-unsigned" } else { "production" }

function Invoke-SignAndVerify([string]$filePath) {
    if ([string]::IsNullOrWhiteSpace($signtoolPath)) {
        throw "signtool.exe was not found on this machine. Install Windows SDK Signing Tools."
    }

    $signArgs = @("sign", "/fd", "SHA256")
    if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) {
        $signArgs += @("/tr", $TimestampUrl, "/td", "SHA256")
    }
    if (-not [string]::IsNullOrWhiteSpace($SignPfxPath)) {
        $signArgs += @("/f", $SignPfxPath)
        if (-not [string]::IsNullOrWhiteSpace($SignPfxPassword)) {
            $signArgs += @("/p", $SignPfxPassword)
        }
    } else {
        $signArgs += @("/sha1", $resolvedThumbprint)
    }
    $signArgs += $filePath

    & $signtoolPath @signArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed for $filePath (exit code $LASTEXITCODE)." }

    & $signtoolPath verify /pa $filePath | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signtool verify /pa failed for $filePath (exit code $LASTEXITCODE)." }

    $auth = Get-AuthenticodeSignature -FilePath $filePath
    if ($auth.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        throw "Authenticode signature status invalid for ${filePath}: $($auth.Status)"
    }
    if ($auth.SignerCertificate -eq $null) {
        throw "Authenticode signature missing SignerCertificate for $filePath."
    }
    $actualThumb = Normalize-Thumbprint $auth.SignerCertificate.Thumbprint
    if ($actualThumb -ne $resolvedThumbprint) {
        throw "Signer certificate thumbprint mismatch for ${filePath}: expected '$resolvedThumbprint', got '$actualThumb'."
    }
}

if ($mustSign) {
    Write-Host "Signing and verifying first-party release binaries (thumbprint=$resolvedThumbprint)..."
    foreach ($relBin in $firstPartyBinaries) {
        $target = Join-Path $portableDir $relBin
        Invoke-SignAndVerify $target
        $signedArtifacts += $relBin
    }
} else {
    Write-Warning "UNSIGNED DEVELOPMENT BUILD (-AllowUnsignedDevelopmentBuild): artifacts are NOT signed and MUST NOT be distributed as production releases."
}

# 9. Portable ZIP
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory($portableDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Portable ZIP created: $zipPath"

# 10. Inno Setup Installer
$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
$installerCreated = $false
$installerStatus = "skipped-iscc-missing"
if (Test-Path $iscc) {
    Write-Host "Compiling Inno Setup installer for v$Version..."
    $isccArgs = @("/DMyAppVersion=$Version", "/DMyAppFileVersion=$expectedFileVersion", "/DMyAppSetupSuffix=$artifactSuffix")
    if ($mustSign) {
        $tsPart = if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) { "/tr `"$TimestampUrl`" /td SHA256 " } else { "" }
        $certPart = if (-not [string]::IsNullOrWhiteSpace($SignPfxPath)) {
            $pwdPart = if (-not [string]::IsNullOrWhiteSpace($SignPfxPassword)) { "/p `"$SignPfxPassword`" " } else { "" }
            "/f `"$SignPfxPath`" $pwdPart"
        } else {
            "/sha1 $resolvedThumbprint "
        }
        $isccArgs += "/DMyUseSignTool=1"
        $isccArgs += "/Sstandard=`"$signtoolPath`" sign /fd SHA256 $tsPart$certPart`$f"
    }
    $isccArgs += (Join-Path $PSScriptRoot "MindTrack.iss")
    & $iscc @isccArgs
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed." }
    if (-not (Test-Path $setupPath)) { throw "Expected installer output not found: $setupPath" }
    $installerCreated = $true
    $installerStatus = "compiled"

    if ($mustSign) {
        Invoke-SignAndVerify $setupPath
        $signedArtifacts += (Split-Path -Leaf $setupPath)
    }
} else {
    Write-Warning "Inno Setup 6 (ISCC.exe) not found; .exe installer was NOT generated. Portable ZIP and signed/dev staging are complete."
}

# 11. Generate Release Manifest and SHA256SUMS from final distributed files
$artifactPaths = @($zipPath)
foreach ($relBin in $firstPartyBinaries) {
    $artifactPaths += (Join-Path $portableDir $relBin)
}
if ($installerCreated) { $artifactPaths += $setupPath }

$artifactHashes = foreach ($ap in $artifactPaths) {
    $h = Get-FileHash -Path $ap -Algorithm SHA256
    [ordered]@{
        name   = Split-Path -Leaf $ap
        bytes  = (Get-Item $ap).Length
        sha256 = $h.Hash
    }
}

$shaLines = foreach ($entry in $artifactHashes) {
    "$($entry.sha256.ToLowerInvariant()) *$($entry.name)"
}
$shaLines | Set-Content -Path $sha256OutPath -Encoding UTF8

$manifestObj = [ordered]@{
    product                    = "TYME"
    version                    = $Version
    fileVersion                = $expectedFileVersion
    builtAtUtc                 = [DateTimeOffset]::UtcNow.ToString("O")
    selfContained              = [bool]$SelfContained
    buildChannel               = $buildChannel
    unsigned                   = [bool]$isUnsignedDev
    signingMode                = $signingMode
    signingCertificateThumbprint = if ($mustSign) { $resolvedThumbprint } else { $null }
    signingCertificateSubject    = if ($mustSign) { $resolvedSubject } else { $null }
    timestampUrl               = if ($mustSign) { $TimestampUrl } else { $null }
    installerCreated           = [bool]$installerCreated
    installerStatus            = $installerStatus
    signedArtifacts            = $signedArtifacts
    artifacts                  = $artifactHashes
}
$manifestObj | ConvertTo-Json -Depth 4 | Set-Content -Path $manifestOutPath -Encoding UTF8
Write-Host "Release manifest written: $manifestOutPath"
Write-Host "SHA-256 checksums written: $sha256OutPath"