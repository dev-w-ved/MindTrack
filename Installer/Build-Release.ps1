param(
    [switch]$SelfContained = $true,
    [switch]$NoRestore = $false,
    [switch]$Clean = $true,
    [string]$Version = "",
    [switch]$RequireSigning = $false,
    [string]$SignCertThumbprint = $env:MINDTRACK_SIGN_CERT_THUMBPRINT,
    [string]$SignPfxPath = $env:MINDTRACK_SIGN_PFX_PATH,
    [string]$SignPfxPassword = $env:MINDTRACK_SIGN_PFX_PASSWORD,
    [string]$TimestampUrl = "https://timestamp.digicert.com",
    [switch]$SkipTests = $false
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $root "Directory.Build.props"
$slnPath = Join-Path $root "MindTrack.sln"
$outputRoot = Join-Path $PSScriptRoot "Output"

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

$portableDir = Join-Path $outputRoot "Portable\TYME"
$zipPath = Join-Path $outputRoot "TYME-v$Version-win-x64-portable.zip"
$setupPath = Join-Path $outputRoot "TYME-Setup-$Version-x64.exe"
$manifestOutPath = Join-Path $outputRoot "TYME-v$Version-manifest.json"
$sha256OutPath = Join-Path $outputRoot "TYME-v$Version-SHA256SUMS.txt"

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

$hasCertConfig = (-not [string]::IsNullOrWhiteSpace($SignCertThumbprint)) -or (-not [string]::IsNullOrWhiteSpace($SignPfxPath))
if ($RequireSigning -and -not $hasCertConfig) {
    throw "Code signing was required (-RequireSigning), but neither MINDTRACK_SIGN_CERT_THUMBPRINT nor MINDTRACK_SIGN_PFX_PATH was configured."
}
if ($RequireSigning -and [string]::IsNullOrWhiteSpace((Find-SignTool))) {
    throw "Code signing was required (-RequireSigning), but signtool.exe was not found on this machine."
}

Write-Host "=== TYME Release Pipeline v$Version (FileVersion=$expectedFileVersion) ==="

Write-Host "Stopping any running TYME processes..."
Get-Process MindTrack -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Get-Process MindTrack.NativeHost -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

# 2. Clean staging outputs
if ($Clean) {
    if (Test-Path $portableDir) { Remove-Item -Recurse -Force $portableDir }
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

# 8. Optional / Required Authenticode Code Signing helper
$signedArtifacts = @()
$signingMode = "unsigned"

function Invoke-SignAndVerify([string]$filePath) {
    $signtool = Find-SignTool
    if ([string]::IsNullOrWhiteSpace($signtool)) {
        throw "signtool.exe was not found on this machine. Install Windows SDK Signing Tools."
    }

    $signArgs = @("sign", "/fd", "SHA256")
    if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) {
        $signArgs += @("/tr", $TimestampUrl, "/td", "SHA256")
    }
    if (-not [string]::IsNullOrWhiteSpace($SignPfxPath)) {
        if (-not (Test-Path $SignPfxPath)) { throw "Signing PFX certificate not found at configured path." }
        $signArgs += @("/f", $SignPfxPath)
        if (-not [string]::IsNullOrWhiteSpace($SignPfxPassword)) {
            $signArgs += @("/p", $SignPfxPassword)
        }
    } else {
        $signArgs += @("/sha1", $SignCertThumbprint.Trim())
    }
    $signArgs += $filePath

    & $signtool @signArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed for $filePath" }

    & $signtool verify /pa $filePath | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "signtool verify failed for $filePath" }

    $auth = Get-AuthenticodeSignature -FilePath $filePath
    if ($auth.Status -ne [System.Management.Automation.SignatureStatus]::Valid) {
        throw "Authenticode signature status invalid for ${filePath}: $($auth.Status)"
    }
}

if ($hasCertConfig) {
    Write-Host "Signing first-party release binaries..."
    foreach ($relBin in $firstPartyBinaries) {
        $target = Join-Path $portableDir $relBin
        Invoke-SignAndVerify $target
        $signedArtifacts += $relBin
    }
    $signingMode = "signed"
} else {
    Write-Host "Unsigned development release mode (set MINDTRACK_SIGN_CERT_THUMBPRINT or MINDTRACK_SIGN_PFX_PATH and pass -RequireSigning for production signing)."
}

# 9. Portable ZIP
Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory($portableDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Portable ZIP created: $zipPath"

# 10. Inno Setup Installer
$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
$installerCreated = $false
if (Test-Path $iscc) {
    Write-Host "Compiling Inno Setup installer for v$Version..."
    $isccArgs = @("/DMyAppVersion=$Version", "/DMyAppFileVersion=$expectedFileVersion")
    if ($hasCertConfig) {
        $signtool = Find-SignTool
        if ([string]::IsNullOrWhiteSpace($signtool)) {
            throw "signtool.exe was not found for Inno Setup uninstaller/installer signing."
        }
        $tsPart = if (-not [string]::IsNullOrWhiteSpace($TimestampUrl)) { "/tr `"$TimestampUrl`" /td SHA256 " } else { "" }
        $certPart = if (-not [string]::IsNullOrWhiteSpace($SignPfxPath)) {
            $pwdPart = if (-not [string]::IsNullOrWhiteSpace($SignPfxPassword)) { "/p `"$SignPfxPassword`" " } else { "" }
            "/f `"$SignPfxPath`" $pwdPart"
        } else {
            "/sha1 $($SignCertThumbprint.Trim()) "
        }
        $isccArgs += "/DMyUseSignTool=1"
        $isccArgs += "/Sstandard=`"$signtool`" sign /fd SHA256 $tsPart$certPart`$f"
    }
    $isccArgs += (Join-Path $PSScriptRoot "MindTrack.iss")
    & $iscc @isccArgs
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed." }
    if (-not (Test-Path $setupPath)) { throw "Expected installer output not found: $setupPath" }
    $installerCreated = $true

    if ($hasCertConfig) {
        Invoke-SignAndVerify $setupPath
        $signedArtifacts += (Split-Path -Leaf $setupPath)
    }
} else {
    Write-Host "Inno Setup 6 (ISCC.exe) not found; skipped .exe installer compilation. MindTrack.iss is ready."
}

# 11. Generate Release Manifest and SHA256SUMS with SHA-256 hashes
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
    product         = "TYME"
    version         = $Version
    fileVersion     = $expectedFileVersion
    builtAtUtc      = [DateTimeOffset]::UtcNow.ToString("O")
    selfContained   = [bool]$SelfContained
    signingMode     = $signingMode
    signedArtifacts = $signedArtifacts
    artifacts       = $artifactHashes
}
$manifestObj | ConvertTo-Json -Depth 4 | Set-Content -Path $manifestOutPath -Encoding UTF8
Write-Host "Release manifest written: $manifestOutPath"
Write-Host "SHA-256 checksums written: $sha256OutPath"
