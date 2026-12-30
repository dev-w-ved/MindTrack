# TYME — Milestone 3 Documentation

> **Historical Development Record:** This document preserves internal engineering notes from Milestone 3 during initial development and is not primary end-user documentation. For current overview, installation, and usage, see the main [README](../../README.md).

> **Identity note:** **TYME** is the product name; internal `MindTrack.*` assemblies and database identifiers are preserved for upgrade compatibility.

## Overview

Milestone 3 adds **Focus Mode** with Win32 window blocking, **Application & Website Usage Limits** with multi-threshold alerts and daily resets, and customizable **Break Reminders** with non-intrusive notifications.

## Implemented Capabilities

- **Database Schema (`Migration 002`)**:
  - Extended `FocusSessions` with `Mode` and `BlockedAttempts` columns in [DatabaseMigrator.cs](../../MindTrack.Data/Migrations/DatabaseMigrator.cs).
  - Created `UsageLimits`, `BreakRules` (seeded with Eye Care 20m, Movement 60m, Hydration 45m, Long Session 90m), and `BreakHistory` tables.
  - Added `SqliteWellbeingRepository` in [SqliteWellbeingRepository.cs](../../MindTrack.Data/Repositories/SqliteWellbeingRepository.cs) and real daily focus streak queries.
- **Focus Mode (`FocusSessionManager`, `Win32WindowBlocker`, `FocusView`)**:
  - Session presets (`15m`, `25m`, `45m`, `60m`, `Custom`), custom focus objective, optional post-focus break (`0m–15m`), and executable blocklist selection.
  - **Strict Shield** enforces blocking via Win32 `ShowWindow(hwnd, SW_MINIMIZE)` (including UWP `ApplicationFrameHost` child matching) in [Win32WindowBlocker.cs](../../MindTrack.Tracking/WindowsIntegration/Win32WindowBlocker.cs); **Flexible Mode** triggers soft-block reminder notifications clearly labeled as reminders.
  - Distraction-free countdown screen with vector circular progress ring, pause/resume, end session, blocked attempts counter, and persistent session history.
- **Usage Limits (`WellbeingMonitorService`, `LimitsView`)**:
  - Per-application daily budgets with persisted 75%, 90%, and 100% alert thresholds, `+15m Extra` daily budget extension (`GrantExtraTimeAsync`), and automatic midnight state resets.
  - Website limits can be configured now and are transparently labeled for Milestone 4 browser extension enforcement.
- **Break Reminders (`WellbeingMonitorService`, `BreaksView`, `MainWindow`)**:
  - Active-usage-only countdown timers that pause automatically during idle, lock, sleep, or manual pause.
  - Customizable intervals, custom reminder creation, Windows tray balloon notifications (`TrayIconService.ShowNotification`), and an in-app bottom-right toast with **Complete**, **Snooze 5m**, and **Dismiss** actions logged to `BreakHistory`.
