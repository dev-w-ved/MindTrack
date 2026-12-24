param(
    [switch]$SelfContained = $true,
    [switch]$NoRestore = $false,
    [string]$Version = "0.1.0"
)

$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
$root = Split-Path -Parent $PSScriptRoot
$outputRoot = Join-Path $PSScriptRoot "Output"
$portableDir = Join-Path $outputRoot "Portable\MindTrack"
$zipPath = Join-Path $outputRoot "MindTrack-v$Version-win-x64-portable.zip"

Write-Host "Stopping any running MindTrack processes..."
Get-Process MindTrack -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Get-Process MindTrack.NativeHost -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

$extraArgs = @("--disable-build-servers", "-m:1")
if ($NoRestore) { $extraArgs += "--no-restore" }

Write-Host "Running automated tests..."
dotnet test (Join-Path $root "MindTrack.Tests\MindTrack.Tests.csproj") -c Release @extraArgs
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

if (Test-Path $portableDir) { Remove-Item -Recurse -Force $portableDir }
New-Item -ItemType Directory -Force -Path $portableDir | Out-Null

$scFlag = if ($SelfContained) { "true" } else { "false" }
$ridArgs = @("-r", "win-x64", "--self-contained", $scFlag)

Write-Host "Publishing MindTrack.App ($scFlag self-contained)..."
dotnet publish (Join-Path $root "MindTrack.App\MindTrack.App.csproj") `
    -c Release @ridArgs `
    -o $portableDir @extraArgs
if ($LASTEXITCODE -ne 0) { throw "Publish MindTrack.App failed." }

Write-Host "Publishing MindTrack.NativeHost..."
dotnet publish (Join-Path $root "MindTrack.NativeHost\MindTrack.NativeHost.csproj") `
    -c Release @ridArgs `
    -o $portableDir @extraArgs
if ($LASTEXITCODE -ne 0) { throw "Publish MindTrack.NativeHost failed." }

$runtimesDir = Join-Path $portableDir "runtimes"
if (Test-Path $runtimesDir) {
    Get-ChildItem -Path $runtimesDir -Directory | Where-Object { $_.Name -ne "win-x64" } | Remove-Item -Recurse -Force
}

# Remove development symbol files from end-user portable/installer output
Get-ChildItem -Path $portableDir -Recurse -Filter "*.pdb" -File | Remove-Item -Force

Write-Host "Copying Browser Extension and Release Documentation..."
Copy-Item -Recurse -Force (Join-Path $root "MindTrack.BrowserExtension") (Join-Path $portableDir "MindTrack.BrowserExtension")
Copy-Item -Force (Join-Path $root "LICENSE") $portableDir
Copy-Item -Force (Join-Path $root "PRIVACY.md") $portableDir
Copy-Item -Force (Join-Path $root "CHANGELOG.md") $portableDir
Copy-Item -Force (Join-Path $root "README.md") $portableDir

Add-Type -AssemblyName System.IO.Compression.FileSystem
if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
[System.IO.Compression.ZipFile]::CreateFromDirectory($portableDir, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Portable ZIP created: $zipPath"

$iscc = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if (Test-Path $iscc) {
    Write-Host "Compiling Inno Setup installer..."
    & $iscc (Join-Path $PSScriptRoot "MindTrack.iss")
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed." }
} else {
    Write-Host "Inno Setup 6 (ISCC.exe) not found; skipped .exe installer compilation. MindTrack.iss is ready."
}
