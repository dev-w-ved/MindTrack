# Changelog

## Unreleased — Production Hardening (2026-12-24)

### Tracking Engine & Lifecycle
- Fixed dual-interface `Win32EventHost` startup crash in `UsageTrackingEngine.StartAsync()` when the same instance serves both `IForegroundMonitor` and `ISystemEventMonitor`; added partial-start rollback and safe `StopAsync()` cleanup.
- Switched `Win32IdleDetector` / `RealWin32IdleSystemProbe` to explicit `TryGetTimeSinceLastInput` failure handling (rate-limited logging) so `GetLastInputInfo` failures report `TrackingState.Unknown` instead of silently counting as `Active`.
- Propagated `TrackingState.Unknown` cleanly across `SessionTimeAccumulator`, `MainViewModel`, `OverviewViewModel`, `TrackingStateToBrushConverter`, and tray tooltips (fixing fallback `"Tracking"` tooltip for non-active states).
- Handled `InvalidOperationException` and `Win32Exception` gracefully during process name lookup in `WindowProcessResolver`.
- Previously committed P0/P1 fixes (`53cba3d`..`c230776`): `IAudioSessionControl` GUID fix, pre-detection idle back-dating, maximized caption window exclusion & 3h media grace cap, browser idle threshold sync, safe atomic backup restore, per-window DI scopes with `DisposeAsync`, monotonic flush/reconcile/retry timers, tracker-first shutdown order, 6-hour periodic maintenance loop, stale startup/Native Messaging path repair, `dotnet publish` NativeHost inclusion, `WebsiteHistoryGeneration` invalidation, persistent `connectNative` port with 500 ms debounce, Focus session 15s checkpointing & crash recovery, and Experimental Developer Mode labeling.

### UI Reliability, Database & Security
- Added centralized exception handling (`IsExecuting`, cooperative cancellation, optional `onError` + global `UnhandledExceptionHandler`) to `AsyncRelayCommand` in `ObservableObject.cs`.
- Removed forced `GC.Collect(2)` and `SetProcessWorkingSetSize(-1, -1)` (`TrimWorkingSet`) from `App.xaml.cs` after resolving the root ViewModel DI scope leak.
- Added SQLite integrity verification (`PRAGMA quick_check`) before promoting newly created backup files, plus bounded retention of up to 5 `mindtrack-pre-restore-*.db` backups alongside 7 regular backups.
- Expanded `MindTrackLogger.SanitizeMessage` to redact `file://` URIs, `C:\Users\<user>` path prefixes, and `password`/`secret`/`token`/`api_key` values in addition to `http://`/`https://` URLs.
- Verified zero unexpected network client APIs across all production projects.

## v0.1.0 (2026-12-21)

### Milestone 1 — Core Foundation & Live Tracking
- Modular .NET WPF solution with SQLite WAL persistence and schema migrations.
- Event-driven Win32 foreground tracking (`SetWinEventHook`), `GetLastInputInfo` idle detection, lock/unlock & suspend/resume handling, and clock-hour/midnight splitting.
- Dark & Light theme system, 9-section collapsible sidebar, real-time Overview dashboard, LiveCharts2 hourly graph, and Win32 system tray integration.

### Milestone 2 — Application Management & Analytics
- 30-day application totals, daily averages, launch counts, sorting, search watermark, and 14-day per-app history chart.
- Multi-day Screen Time & Analytics hub (`Today`, `7D`, `30D`, `Custom`) with trend & category charts plus dependency-free CSV and PDF report export.

### Milestone 3 — Focus Mode, Usage Limits & Break Reminders
- Focus Mode with presets (`15m–60m` & custom), circular progress ring, Win32 Strict Shield (`SW_MINIMIZE`) vs. Flexible soft-block reminders, post-focus break timer, and streaks.
- Application daily limits with 75%/90%/100% alerts, `+15m Extra` daily grants, and automatic daily resets.
- Active-time break reminders (Eye Care 20m, Movement 60m, Hydration 45m, Long Session 90m, and custom rules) with Windows notifications and Snooze/Complete/Dismiss actions.

### Milestone 4 — Chrome & Edge Extension & Website Tracking
- Manifest V3 extension (`MindTrack.BrowserExtension`) tracking active focused non-incognito domain time.
- Secure Native Messaging host (`MindTrack.NativeHost.exe`) + per-user ACL Named Pipe bridge (`BrowserBridgeServer`).
- Websites view, 1-click native bridge registration, website daily limits, and Strict Focus website blocking.

### Milestone 5 — Intelligent Insights, Wellbeing Score & Routines
- Transparent 0–100 Digital Wellbeing Score across 5 habit factors with 30-day trend chart.
- Local predictive analytics (baseline-gated to 3+ historical days), smart behavioral insights, sleep/digital routine monitoring with bedtime reminders, and optional gamification milestones.

### Milestone 6 — Release Packaging, Reliability & Hardening
- Startup data retention pruning (`DataRetentionDays`) and Settings About documentation links.
- Verified Win32 foreground hook startup handshake, automatic hook recovery, and monotonic Stopwatch duration accounting immune to clock shifts.
- Manifest V3 event-driven browser extension tracking (`chrome.storage.local` checkpoints + `chrome.alarms` reconciliation) and bounded 64 KB Native Messaging / Named Pipe bridge.
- SQLite initialization-time WAL setup, startup `PRAGMA quick_check` corruption preservation and backup restore, `TaskbarCreated` tray icon recovery, URL-sanitized rotated diagnostic logs (`Settings -> Open Diagnostic Logs`), website history clearing, and responsive DPI scaling (`800x500` min size).
- Inno Setup installer script (`Installer/MindTrack.iss`), portable ZIP packager (`Installer/Build-Release.ps1`), MIT license, privacy policy, and contribution guide.
