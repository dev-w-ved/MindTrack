# Installer & Release Packaging

Contains the Windows installer and release packaging configuration for **TYME**:

- [`MindTrack.iss`](MindTrack.iss): Inno Setup 6 script (preserving MindTrack's `AppId`, `Run` startup value name, single-instance mutex, and `%LocalAppData%\MindTrack\` data directory for seamless upgrades without deleting user history on uninstall) that packages the portable release output and produces `Installer/Output/TYME-Setup-<version>-x64.exe`.
- [`Build-Release.ps1`](Build-Release.ps1): Runs the Release test suite, publishes `MindTrack.App` and `MindTrack.NativeHost`, bundles `MindTrack.BrowserExtension` and root docs (`LICENSE`, `PRIVACY.md`, `CHANGELOG.md`, `README.md`), generates `SHA256SUMS.txt` and `manifest.json`, creates the portable ZIP, and compiles `MindTrack.iss` if Inno Setup 6 is installed.
- [`InstallerInfo.txt`](InstallerInfo.txt): Privacy, local storage, startup, and uninstall summary displayed in the installer before setup begins.

## Distribution Channels Explained

| Variant | Output Pattern | Signed? | Intended Use |
| :--- | :--- | :--- | :--- |
| **Unsigned Development Beta** (`-AllowUnsignedDevelopmentBuild`) | `TYME-v<ver>-win-x64-portable-UNSIGNED-DEV.zip` | No (`unsigned: true` in manifest) | Current `v0.1.0` public beta ZIP and local testing; triggers Windows SmartScreen Unknown Publisher prompt |
| **Production Portable ZIP** | `TYME-v<ver>-win-x64-portable.zip` | Yes (all 8 first-party `.exe`/`.dll` binaries) | Signed portable distribution when code-signing credentials are present |
| **Production Windows Installer** | `TYME-Setup-<ver>-x64.exe` | Yes (app binaries + setup executable + uninstaller) | Standard per-user Windows installer built when both code signing and Inno Setup 6 (`ISCC.exe`) are present |

## Prerequisites for a Signed Production Release

By default, running `Build-Release.ps1` **enforces Authenticode signing** (`-RequireSigning` behavior) and fails pre-flight rather than producing an unsigned production build.

1. **Windows Code Signing Certificate** configured via either:
   - `MINDTRACK_SIGN_CERT_THUMBPRINT` (certificate in `Cert:\CurrentUser\My` or `Cert:\LocalMachine\My` with private key and Code Signing EKU), **or**
   - `MINDTRACK_SIGN_PFX_PATH` and `MINDTRACK_SIGN_PFX_PASSWORD`
   - *(Optional identity guardrails)* `MINDTRACK_SIGN_EXPECTED_THUMBPRINT` / `MINDTRACK_SIGN_EXPECTED_SUBJECT`
2. **Windows SDK Signing Tools** (`signtool.exe` on `PATH` or under `Program Files (x86)\Windows Kits\10\bin`).
3. **Inno Setup 6** installed at `C:\Program Files (x86)\Inno Setup 6\ISCC.exe` to generate the `.exe` setup installer alongside the portable ZIP.

```powershell
# Production release (fails if signing certificate or signtool.exe is missing)
powershell -ExecutionPolicy Bypass -File .\Installer\Build-Release.ps1 -Version 0.1.0

# Development-only unsigned build (explicitly tagged UNSIGNED-DEV)
powershell -ExecutionPolicy Bypass -File .\Installer\Build-Release.ps1 -Version 0.1.0 -AllowUnsignedDevelopmentBuild
```
