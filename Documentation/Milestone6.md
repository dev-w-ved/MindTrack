# TYME — Milestone 6 Documentation

> **Identity note:** **TYME** is the user-facing product name; internal `MindTrack.*` solution projects, `MindTrack.iss` (`AppId`), and `%LocalAppData%\MindTrack\` data paths remain for seamless upgrades.

## Overview

Milestone 6 completes **TYME v0.1.0** for public release with automatic data retention management, Settings About/policy links, open-source repository documentation, an Inno Setup installer script, and portable Windows x64 release packaging.

## Implemented Capabilities

- **Data Retention & Lifecycle**:
  - Updated `PurgeHistoryOlderThanAsync` in [SqliteUsageRepository.cs](file:///d:/Screentime/MindTrack.Data/Repositories/SqliteUsageRepository.cs) to prune both application and website usage history older than the configured `DataRetentionDays`.
  - Wired automatic retention cleanup at startup in [App.xaml.cs](file:///d:/Screentime/MindTrack.App/App.xaml.cs) and added a retention period selector (`30d`, `90d`, `180d`, `1 year`, `Keep indefinitely`) plus About document actions in [SettingsViewModel.cs](file:///d:/Screentime/MindTrack.App/ViewModels/SettingsViewModel.cs) and [SettingsView.xaml](file:///d:/Screentime/MindTrack.App/Views/SettingsView.xaml).
- **Public Release Repository Documentation**:
  - [LICENSE](file:///d:/Screentime/LICENSE) (MIT License)
  - [PRIVACY.md](file:///d:/Screentime/PRIVACY.md)
  - [CONTRIBUTING.md](file:///d:/Screentime/CONTRIBUTING.md)
  - [CHANGELOG.md](file:///d:/Screentime/CHANGELOG.md)
- **Installer & Portable Packaging (`Installer/`)**:
  - [MindTrack.iss](file:///d:/Screentime/Installer/MindTrack.iss) & [InstallerInfo.txt](file:///d:/Screentime/Installer/InstallerInfo.txt): Inno Setup 6 script with startup permission disclosure, optional Windows startup shortcut, clean upgrade/uninstall process termination, and registry cleanup.
  - [Build-Release.ps1](file:///d:/Screentime/Installer/Build-Release.ps1): Publishes `MindTrack.App` and `MindTrack.NativeHost`, bundles `MindTrack.BrowserExtension` and release docs into `Installer/Output/Portable/TYME/`, archives `TYME-v0.1.0-win-x64-portable.zip`, and compiles `MindTrack.iss` when Inno Setup 6 is installed.
