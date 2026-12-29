# Changelog

## v0.1.0 (TYME Rebranding — 2026-12-27)

### Brand Identity & Compatibility
- Rebranded user-facing product identity from **MindTrack** to **TYME** across the desktop window, sidebar, Welcome screen, About section, system tray menu/tooltips, notifications, dialogs, exported CSV/PDF reports, browser extension, installer, assembly metadata, and release documentation.
- Integrated the official TYME halftone illustration and generated faithful multi-resolution Windows icons (`tyme-app.ico`, `tyme-tray.ico`, `tyme-installer.ico` at `16`–`256` px), primary logo variants (`tyme-logo-source.jpg`, `tyme-logo-original.webp`, `tyme-logo.png`, `tyme-logo-transparent.png`, `tyme-logo-dark.png`, `tyme-logo-light.png`, `tyme-mark.png`), and Chrome/Edge extension icons (`16`, `32`, `48`, `128`).
- Preserved backward compatibility for upgrades from earlier MindTrack builds: same Inno Setup `AppId`, local SQLite directory (`%LocalAppData%\MindTrack\mindtrack.db`), startup `Run` key name (`MindTrack`), single-instance mutex, `com.mindtrack.bridge` Native Messaging host ID, `MindTrack.BrowserBridge.<user-hash>` pipe name, IPC Protocol v2 authentication, and Chrome/Edge extension ID.
- Updated installer output naming to `TYME-Setup-0.1.0-x64.exe` and added legacy shortcut cleanup on in-place upgrades.

## v0.1.0 (Earlier MindTrack History — 2026-12-21)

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

### Post-Release Audit & Production Hardening (P0–P2)
- Fixed dual-interface `Win32EventHost` initialization in `UsageTrackingEngine.StartAsync()` so shared-host fallback no longer throws on `ISystemEventMonitor.Start()`, added partial-initialization rollback and cleanup, and prevented duplicate tracking loops.
- Replaced silent `TimeSpan.Zero` fallback on `GetLastInputInfo` failure with explicit `MeasurementUnavailable` signaling, rate-limited diagnostic warnings, and conservative `TrackingState.Unknown` classification across engine, UI, and system tray.
- Centralized `AsyncRelayCommand` exception handling (logging unexpected errors, ignoring cancellation cleanly, restoring `IsExecuting`, and surfacing rate-limited user alerts without raw stack traces).
- Hardened SQLite backups with pre-commit integrity checks (`PRAGMA quick_check`), bounded retention for rolling backups (7 daily) and pre-restore snapshots (5), safe two-step atomic Restore, and periodic background maintenance.
- Hardened idle/browser accuracy (`IAudioSessionControl` COM GUID fix, idle back-dating on Active -> Idle transition, maximized-window fullscreen exclusion + 3h media grace cap, synced desktop idle thresholds, persistent `connectNative` port with 500 ms debounce, history-generation invalidation, and `MindTrack.NativeHost` publish inclusion).
- Expanded `MindTrackLogger` redaction (`file://`, user profile paths, secret pairs), added CSV formula-injection neutralization (`CsvSanitizer`), scoped DI ViewModels per window, removed forced `GC.Collect`/working-set trimming, and throttled idle UI refresh queries.
- Final Production Hardening (Schema v5 & IPC v2): added `AppIdentityHelper` and Schema v5 `IdentityKey` migration preserving legacy data while separating distinct executable paths; guaranteed preservation of critical tracking boundaries and error propagation under evaluation queue saturation; hardened monotonic clock/DST/timezone-change attribution and `WM_TIMECHANGE` handling; replaced recovery journal aggregate deduplication with canonical SHA-256 content signatures; enforced Protocol v2 HMAC-SHA256 challenge-response, sequence replay protection, and client process validation on the named pipe IPC channel (`PRIVACY.md` updated); and standardized `BEGIN IMMEDIATE` transactions across SQLite WAL repositories.
