# TYME — Milestone 6 Documentation

> **Historical Development Record:** This document preserves internal engineering notes from Milestone 6 during initial development and is not primary end-user documentation. For current overview, installation, and usage, see the main [README](../../README.md).

> **Identity note:** **TYME** is the user-facing product name; internal `MindTrack.*` solution projects, `MindTrack.iss` (`AppId`), and `%LocalAppData%\MindTrack\` data paths remain for seamless upgrades.

## Overview

Milestone 6 completes **TYME v0.1.0** for public release with automatic data retention management, Settings About/policy links, open-source repository documentation, an Inno Setup installer script, and portable Windows x64 release packaging.

## Implemented Capabilities

- **Data Retention & Lifecycle**:
  - Updated `PurgeHistoryOlderThanAsync` in [SqliteUsageRepository.cs](../../MindTrack.Data/Repositories/SqliteUsageRepository.cs) to prune both application and website usage history older than the configured `DataRetentionDays`.
  - Wired automatic retention cleanup at startup in [App.xaml.cs](../../MindTrack.App/App.xaml.cs) and added a retention period selector (`30d`, `90d`, `180d`, `1 year`, `Keep indefinitely`) plus About document actions in [SettingsViewModel.cs](../../MindTrack.App/ViewModels/SettingsViewModel.cs) and [SettingsView.xaml](../../MindTrack.App/Views/SettingsView.xaml).
- **Public Release Repository Documentation**:
  - [LICENSE](../../LICENSE) (MIT License)
  - [PRIVACY.md](../../PRIVACY.md)
  - [CONTRIBUTING.md](../../CONTRIBUTING.md)
  - [CHANGELOG.md](../../CHANGELOG.md)
- **Installer & Portable Packaging (`Installer/`)**:
  - [MindTrack.iss](../../Installer/MindTrack.iss) & [InstallerInfo.txt](../../Installer/InstallerInfo.txt): Inno Setup 6 script with startup permission disclosure, optional Windows startup shortcut, clean upgrade/uninstall process termination, and registry cleanup.
  - [Build-Release.ps1](../../Installer/Build-Release.ps1): Publishes `MindTrack.App` and `MindTrack.NativeHost`, bundles `MindTrack.BrowserExtension` and release docs into `Installer/Output/Portable/TYME/`, archives `TYME-v0.1.0-win-x64-portable.zip`, and compiles `MindTrack.iss` when Inno Setup 6 is installed.
