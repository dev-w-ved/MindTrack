# Installer & Release Packaging

Contains the Windows installer and release packaging configuration for TYME:

- `MindTrack.iss`: Inno Setup 6 script (preserving MindTrack's `AppId` for seamless in-place upgrades and passing 4-part `MyAppFileVersion`) that packages the portable release output and produces `Installer/Output/TYME-Setup-<version>-x64.exe`.
- `Build-Release.ps1`: Runs the Release test suite, publishes `MindTrack.App` and `MindTrack.NativeHost`, bundles `MindTrack.BrowserExtension` and release docs into `Installer/Output/Portable/TYME/`, requires valid Authenticode signing and certificate-identity verification for production releases (fail-closed if missing/invalid/unverified), allows explicit `-AllowUnsignedDevelopmentBuild` test builds clearly labeled `UNSIGNED-DEV`, generates the release manifest + `SHA256SUMS` + portable ZIP, and invokes Inno Setup 6 (`ISCC.exe`) if installed.
- `InstallerInfo.txt`: Privacy and permission summary shown before setup begins.
