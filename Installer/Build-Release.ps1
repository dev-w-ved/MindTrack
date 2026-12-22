param(
    [switch]$SelfContained = $false,
    [string]$Version = "0.1.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outputRoot = Join-Path $PSScriptRoot "Output"
$portableDir = Join-Path $outputRoot "Portable\MindTrack"
$zipPath = Join-Path $outputRoot "MindTrack-v$Version-win-x64-portable.zip"

Write-Host "Stopping any running MindTrack processes..."
Get-Process MindTrack -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Get-Process MindTrack.NativeHost -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

Write-Host "Running automated tests..."
dotnet test (Join-Path $root "MindTrack.Tests\MindTrack.Tests.csproj") -c Release --disable-build-servers
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

if (Test-Path $portableDir) { Remove-Item -Recurse -Force $portableDir }
New-Item -ItemType Directory -Force -Path $portableDir | Out-Null

$scFlag = if ($SelfContained) { "true" } else { "false" }

Write-Host "Publishing MindTrack.App ($scFlag self-contained)..."
dotnet publish (Join-Path $root "MindTrack.App\MindTrack.App.csproj") `
    -c Release -r win-x64 --self-contained $scFlag `
    -o $portableDir --disable-build-servers
if ($LASTEXITCODE -ne 0) { throw "Publish MindTrack.App failed." }

Write-Host "Publishing MindTrack.NativeHost..."
dotnet publish (Join-Path $root "MindTrack.NativeHost\MindTrack.NativeHost.csproj") `
    -c Release -r win-x64 --self-contained $scFlag `
    -o $portableDir --disable-build-servers
if ($LASTEXITCODE -ne 0) { throw "Publish MindTrack.NativeHost failed." }

Write-Host "Copying Browser Extension and Release Documentation..."
Copy-Item -Recurse -Force (Join-Path $root "MindTrack.BrowserExtension") (Join-Path $portableDir "MindTrack.BrowserExtension")
Copy-Item -Force (Join-Path $root "LICENSE") $portableDir
Copy-Item -Force (Join-Path $root "PRIVACY.md") $portableDir
Copy-Item -Force (Join-Path $root "CHANGELOG.md") $portableDir
Copy-Item -Force (Join-Path $root "README.md") $portableDir

if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path "$portableDir\*" -DestinationPath $zipPath -CompressionLevel Optimal
Write-Host "Portable ZIP created: $zipPath"

$iscc = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if (Test-Path $iscc) {
    Write-Host "Compiling Inno Setup installer..."
    & $iscc (Join-Path $PSScriptRoot "MindTrack.iss")
    if ($LASTEXITCODE -ne 0) { throw "ISCC failed." }
} else {
    Write-Host "Inno Setup 6 (ISCC.exe) not found; skipped .exe installer compilation. MindTrack.iss is ready."
}
