# Installer & Release Packaging

Contains the Windows installer and release packaging configuration for TYME:

- `MindTrack.iss`: Inno Setup 6 script (preserving MindTrack's `AppId` for seamless in-place upgrades and passing 4-part `MyAppFileVersion`) that packages the portable release output and produces `Installer/Output/TYME-Setup-<version>-x64.exe`.
- `Build-Release.ps1`: Runs the Release test suite, publishes `MindTrack.App` and `MindTrack.NativeHost`, bundles `MindTrack.BrowserExtension` and release docs into `Installer/Output/Portable/TYME/`, optionally Authenticode-signs all first-party binaries (`-RequireSigning` enforces certificate configuration), generates `TYME-v<version>-manifest.json` + `TYME-v<version>-SHA256SUMS.txt` + `TYME-v<version>-win-x64-portable.zip`, and invokes Inno Setup 6 (`ISCC.exe`) if installed.
- `InstallerInfo.txt`: Privacy and permission summary shown before setup begins.
