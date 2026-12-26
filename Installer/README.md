# Installer & Release Packaging

Contains the Windows installer and release packaging configuration for MindTrack:

- `MindTrack.iss`: Inno Setup 6 script that packages the portable release output and produces `Installer/Output/MindTrack-v0.1.0-win-x64-Setup.exe`.
- `Build-Release.ps1`: Runs the Release test suite, publishes `MindTrack.App` and `MindTrack.NativeHost`, bundles `MindTrack.BrowserExtension` and release docs into `Installer/Output/Portable/MindTrack/`, creates `MindTrack-v0.1.0-win-x64-portable.zip`, and invokes Inno Setup 6 (`ISCC.exe`) if installed.
- `InstallerInfo.txt`: Privacy and permission summary shown before setup begins.
