# TYME — Milestone 4 Documentation

> **Historical Development Record:** This document preserves internal engineering notes from Milestone 4 during initial development and is not primary end-user documentation. For current overview, installation, and usage, see the main [README](../../README.md).

> **Identity note:** **TYME** is the user-facing product name; `MindTrack.BrowserExtension`, `MindTrack.NativeHost`, and `com.mindtrack.bridge` retain legacy `MindTrack` technical names for browser extension compatibility.

## Overview

Milestone 4 delivers **Chrome and Microsoft Edge browser integration** (`MindTrack.BrowserExtension`), a secure per-user **Native Messaging + Named Pipe bridge** (`MindTrack.NativeHost`), **Website domain tracking & categorization**, **Website daily limits**, and **Strict Focus website blocking**.

## Implemented Capabilities

- **Database Schema (`Migration 003_Milestone4Websites`)**:
  - Added `Websites`, `WebsiteSessions`, and `DailyWebsiteUsage` tables in [DatabaseMigrator.cs](../../MindTrack.Data/Migrations/DatabaseMigrator.cs) and [SqliteWebsiteRepository.cs](../../MindTrack.Data/Repositories/SqliteWebsiteRepository.cs).
- **Domain Normalization & Categorization**:
  - Implemented [WebsiteCategorizer.cs](../../MindTrack.Core/Services/WebsiteCategorizer.cs) with domain normalization (`www.` removal) and smart defaults across Productive, Education, Communication, Social, and Entertainment websites.
- **Secure Local Communication (`MindTrack.NativeHost` + `BrowserBridgeServer`)**:
  - Built [Program.cs](../../MindTrack.NativeHost/Program.cs) as a native messaging stdio host forwarding length-prefixed JSON over a per-user ACL-restricted Windows Named Pipe (`MindTrack.BrowserBridge.<user-hash>`) to [BrowserBridgeServer.cs](../../MindTrack.Tracking/WindowsIntegration/BrowserBridgeServer.cs).
  - Supports 1-click Chrome (`HKCU\Software\Google\Chrome\NativeMessagingHosts\com.mindtrack.bridge`) and Microsoft Edge (`HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.mindtrack.bridge`) manifest registration.
- **Chrome & Edge Manifest V3 Extension (`MindTrack.BrowserExtension`)**:
  - Created [manifest.json](../../MindTrack.BrowserExtension/manifest.json) (deterministic pinned extension ID `lhhbeldiebmhccdjinllhfbbdeehoche`), [background.js](../../MindTrack.BrowserExtension/background.js), [popup.html](../../MindTrack.BrowserExtension/popup.html), and [blocked.html](../../MindTrack.BrowserExtension/blocked.html).
  - Tracks active focused tab hostnames only; ignores background tabs, incognito windows, internal URLs, page contents, and passwords.
  - Enforces Strict Focus website blocks by redirecting blocked domains to `blocked.html`.
- **Websites UI & Website Limits**:
  - Built [WebsitesViewModel.cs](../../MindTrack.App/ViewModels/WebsitesViewModel.cs) and [WebsitesView.xaml](../../MindTrack.App/Views/WebsitesView.xaml) with today/7-day summaries, setup guide, live bridge status, category editing, and exclusion toggles.
  - Extended [WellbeingMonitorService.cs](../../MindTrack.Tracking/SessionManager/WellbeingMonitorService.cs) and [LimitsView.xaml](../../MindTrack.App/Views/LimitsView.xaml) so website daily limits trigger 75%/90%/100% alerts and support `+15m Extra` daily grants.
