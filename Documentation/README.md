# TYME Documentation Index

**TYME** (*Understand your time. Take control of your day.*) is documented across root project guides, UI design specifications, and historical development records.

> **Compatibility note:** The public product name is **TYME**. Internal solution projects, C# namespaces, SQLite paths (`%LocalAppData%\MindTrack\mindtrack.db`), Native Messaging identifiers (`com.mindtrack.bridge`), and installer metadata intentionally retain the legacy **MindTrack** identifier for upgrade compatibility.

## Primary Documentation

- [Project README](../README.md) — Overview, v0.1.0 download, installation, features, browser extension setup, and build guide
- [Privacy Policy](../PRIVACY.md) — Data handling, local SQLite storage, DPAPI + HMAC-SHA256 IPC, log redaction, and history deletion
- [Changelog](../CHANGELOG.md) — Release history and production-hardening notes
- [Contributing Guide](../CONTRIBUTING.md) — Solution layout, build/test workflow, and contributor guidelines
- [MIT License](../LICENSE) — Open-source software license
- [Design System](DesignSystem.md) — Obsidian Dark & Warm Stone Light color tokens (`#101010` / `#C4F06A`), typography, and chart palette

## Component & Packaging Guides

- [Browser Extension Guide](../MindTrack.BrowserExtension/README.md) — Manifest V3 companion setup and permission scope
- [Installer & Release Pipeline](../Installer/README.md) — Portable ZIP packaging, Authenticode signing requirements, and Inno Setup 6 (`MindTrack.iss`)
- [Official Website](../website/README.md) — React + TypeScript + Vite website and Cloudflare Pages / static deployment guide

## Historical Development Records

The documents in [DevelopmentHistory/](DevelopmentHistory/) preserve milestone-by-milestone engineering notes written during initial implementation. They are retained for contributor traceability and are not primary end-user documentation:

- [Milestone 1](DevelopmentHistory/Milestone1.md) — Core WPF architecture, Win32 foreground/idle tracking, SQLite WAL persistence, tray host
- [Milestone 2](DevelopmentHistory/Milestone2.md) — Expanded Applications view, multi-day Screen Time analytics, CSV & vector PDF export
- [Milestone 3](DevelopmentHistory/Milestone3.md) — Focus Mode (Strict Shield & Flexible), usage limits, active-time break reminders
- [Milestone 4](DevelopmentHistory/Milestone4.md) — Chrome/Edge MV3 extension, Native Messaging host, website domain tracking & blocking
- [Milestone 5](DevelopmentHistory/Milestone5.md) — Digital Wellbeing Score, smart insights, baseline-gated forecasts, sleep routines, gamification
- [Milestone 6](DevelopmentHistory/Milestone6.md) — Retention pruning, About links, privacy/release docs, Inno Setup installer & release script
