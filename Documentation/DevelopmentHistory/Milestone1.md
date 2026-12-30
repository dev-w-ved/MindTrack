# TYME — Milestone 1 Documentation

> **Historical Development Record:** This document preserves internal engineering notes from Milestone 1 during initial development (references to `net8.0` and the initial Milestone 1 color palette were later updated to `.NET 10` and the Obsidian + Electric Lime palette). It is retained for historical reference and is not primary end-user documentation. For current information, see the main [README](../../README.md).

## Overview

Milestone 1 establishes the core TYME desktop architecture (internally organized under legacy `MindTrack.*` namespaces and projects) and delivers a functioning native Windows desktop application with live foreground application tracking, inactivity detection, persistent SQLite storage, a Dark/Light WPF design system, and system tray integration.

## Implemented Projects & Responsibilities

- **`MindTrack.Core`** (`net8.0`): Domain models (`AppRecord`, `UsageSession`, `DailyUsageSummary`, `UserSettings`, `DashboardSnapshot`, `HourlyActivityPoint`, `TrackingState`), service/repository interfaces, `AppCategorizer`, and `DurationFormatter`.
- **`MindTrack.Data`** (`net8.0`): `Microsoft.Data.Sqlite` persistence with WAL mode, `DatabaseMigrator` (`001_InitialCoreSchema`), `SqliteUsageRepository` (checkpoint-safe session slice upserts + `DailyUsage` recalculation + online SQLite backup), and `SqliteSettingsRepository`.
- **`MindTrack.Tracking`** (`net8.0-windows`):
  - `Win32EventHost`: Dedicated Win32 message-loop thread hosting `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)`, `WTSRegisterSessionNotification` (session lock/unlock), and `WM_POWERBROADCAST` (system suspend/resume).
  - `WindowProcessResolver`: Resolves foreground executables via `GetForegroundWindow`, `GetWindowThreadProcessId`, `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)`, `QueryFullProcessImageName`, and UWP child window resolution for `ApplicationFrameHost.exe`. Automatically excludes TYME itself and lock-screen processes (`lockapp.exe`, `logonui.exe`).
  - `Win32IdleDetector`: Uses `GetLastInputInfo` and unsigned 32-bit tick arithmetic to handle 49.7-day tick wraparound cleanly.
  - `SessionTimeAccumulator` & `UsageTrackingEngine`: Separates active screen time from idle time, splits usage cleanly across clock-hour and midnight boundaries, clamps sleep gaps, ignores backwards clock adjustments, and batches writes to SQLite every 30 seconds (and on lock/suspend/shutdown).
  - `RegistryStartupManager`: Manages optional Windows user-session startup (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`).
- **`MindTrack.Intelligence`** (`net8.0`): `Milestone1InsightsService` generating factual observations strictly from recorded database and live usage data (or an empty-state message when under 1 minute is recorded).
- **`MindTrack.App`** (`net8.0-windows`, WPF):
  - `DarkTheme.xaml` & `LightTheme.xaml` implementing the historical Milestone 1 initial color palette (`#101114`, `#15171B`, `#1C1F25`, `#8B7CFF`, `#54D6B5`, `#F4F4F5`, `#92949D`, `#F5B85B`, `#F16C75`; later superseded by TYME's current Obsidian + Electric Lime palette documented in [DesignSystem.md](../DesignSystem.md)) with runtime theme switching and DWM dark/light titlebar integration.
  - Collapsible left sidebar with all 9 navigation sections (`Overview`, `Screen Time`, `Applications`, `Websites`, `Focus`, `Limits`, `Breaks`, `Insights`, `Settings`), tracking status indicator, theme switcher, and version footer.
  - Live `Overview` dashboard with Today's Active vs Elapsed/Idle Screen Time, yesterday comparison, daily goal progress bar, Usage Summary horizontal segmented bar, Top 5 Most Used Applications with extracted native icons (`SHGetFileInfo`), LiveCharts2 24-hour activity chart, data-backed Smart Insights, and Quick Actions (`Start Focus Session`, `View Applications`, `Set Screen-Time Goal` modal, `Take a Break` countdown modal).
  - Functional `Screen Time` (per-date session slice log), `Applications` (search, category filter, live category editing, exclusion toggle, detail panel), and `Settings` (startup, tray close behavior, idle threshold, goal slider, database backup, CSV export, history deletion).
  - `TrayIconService`: Lightweight Win32 `Shell_NotifyIconW` tray host with themed WPF context menu (`Open TYME`, `View Today's Screen Time`, `Start Focus Mode`, `Pause/Resume Tracking`, `Exit Application`).
  - Single-instance enforcement via Mutex and `EventWaitHandle` activation.
- **`MindTrack.Tests`** (`net8.0-windows`, xUnit): Automated unit and integration tests for time accumulation, midnight splitting, sleep-gap clamping, tick wraparound, SQLite checkpoint idempotency, settings persistence, backups, categorization, insights, and tracking engine lifecycle.

## Framework Note

`Directory.Build.props` currently sets `MindTrackTargetFramework` to `net8.0-windows` (`net8.0` for non-UI libraries) to match the `.NET 8.0.428` SDK installed on this machine, and can be switched to `net10.0-windows` (`net10.0`) once the .NET 10 SDK is installed.

## Verification Summary (Release Build)

- **Build**: `MindTrack.sln` builds in `Debug` and `Release` with `0` C# errors and `0` C# warnings (`LiveChartsCore.SkiaSharpView.WPF 2.0.0-rc4.5` emits standard NuGet `NU1701` compatibility notices for transitive `OpenTK`/`SkiaSharp.Views.WPF`).
- **Automated Tests**: `13 / 13` tests passed in `MindTrack.Tests` (`Release` configuration).
- **Runtime Benchmark (`MindTrack.exe --minimized`, 35s observation)**:
  - Process stayed alive cleanly with zero runtime error log entries (`mindtrack-errors.log` absent).
  - Steady-state background CPU across 30s (`t=5s` to `t=35s`): **`0.003%`**.
  - Memory footprint (`--minimized` tray background mode at `t=35s`): **`88.25 MB` Working Set / `87.52 MB` Private Memory** (WPF + .NET 8 desktop runtime baseline; reducing below 50 MB in Milestone 6 can be achieved by splitting the background Win32 tracker into a pure console/worker process without loading WPF assemblies while minimized).
  - Windowed UI footprint (`Overview` with LiveCharts2/SkiaSharp active at `t=5s`): **`287.04 MB` Working Set / `212.73 MB` Private Memory**.
