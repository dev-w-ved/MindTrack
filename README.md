# TYME

**Understand your time. Take control of your day.**

TYME is a Windows digital wellbeing application that helps you understand and manage your screen time. Built natively for Windows 10 and Windows 11 with C#, .NET 10, WPF, SQLite, and Win32 APIs.

> **Rebranding note:** TYME was previously developed under the name **MindTrack**. To guarantee seamless upgrades without data loss, internal technical identifiers — including `%LocalAppData%\MindTrack\mindtrack.db`, `MindTrack.NativeHost.exe`, `com.mindtrack.bridge`, and the solution/project names — are intentionally preserved.

## Milestone 1 Status (Implemented)

- **Modular Solution Architecture**: Clean separation across `MindTrack.Core`, `MindTrack.Data`, `MindTrack.Tracking`, `MindTrack.Intelligence`, `MindTrack.App`, and `MindTrack.Tests`.
- **Win32 Foreground & Idle Tracking Engine**:
  - Event-driven foreground monitoring via `SetWinEventHook(EVENT_SYSTEM_FOREGROUND)` on a dedicated message-loop host (`Win32EventHost`) paired with `GetForegroundWindow`, `GetWindowThreadProcessId`, `QueryFullProcessImageName`, and UWP child window resolution for `ApplicationFrameHost.exe`.
  - Inactivity detection via `GetLastInputInfo` with 32-bit tick wraparound protection and configurable idle threshold.
  - Windows session lock/unlock (`WTSRegisterSessionNotification`) and power suspend/resume (`WM_POWERBROADCAST`) handling.
  - Automatic exclusion of TYME's own process and lock screen processes, midnight and clock-hour slice splitting, sleep-gap clamping, and batched SQLite writes.
- **SQLite Persistence**:
  - Local-first database at `%LocalAppData%\MindTrack\mindtrack.db` using `Microsoft.Data.Sqlite` in WAL mode, with versioned `SchemaMigrations`, indexed tables (`Applications`, `UsageSessions`, `DailyUsage`, `FocusSessions`, `UserSettings`), CSV export, and online SQLite backup.
- **Modern WPF UI & System Tray Integration**:
  - Obsidian Dark theme (`#101010` / `#141414` / `#171717` with `#C4F06A` Electric Lime accent) and Warm Stone Light theme (`#F7F7F7` / `#FFFFFF` with `#4D7C0F` Botanical Lime accent) with live runtime switching.
  - Collapsible left sidebar with 9 sections (`Overview`, `Screen Time`, `Applications`, `Websites`, `Focus`, `Limits`, `Breaks`, `Insights`, `Settings`).
  - Overview dashboard with Today's Active vs Elapsed Screen Time, Yesterday comparison, Daily Goal progress, Usage Summary segmented bar, Top 5 Most Used Applications with real extracted icons, LiveCharts2 hourly activity graph, data-backed Smart Insights, and Quick Actions.
  - Lightweight Win32 `Shell_NotifyIconW` system tray integration (`Open TYME`, `View Today's Screen Time`, `Start Focus Mode`, `Pause/Resume Tracking`, `Exit Application`).

## Milestone 2 Status (Implemented)

- **Expanded Application Management**: 30-day application totals, daily average usage, 30-day launch counts, longest session tracking, sorting (`Today`, `7 Days`, `30 Days`, `Name`), search watermark, category filtering, and a 14-day per-app LiveCharts2 history chart.
- **Analytics & Reports Hub (`Screen Time`)**: Date range presets (`Today`, `Last 7 Days`, `Last 30 Days`, `Custom Range`), LiveCharts2 screen-time trend and category breakdown charts, productive vs. unproductive comparison, ranked application breakdown, chronological session timeline, and dependency-free **CSV & PDF report export**.
- **Documentation**: See [Documentation/Milestone2.md](Documentation/Milestone2.md).

## Milestone 3 Status (Implemented)

- **Focus Mode**: 15/25/45/60m & custom countdown timers, circular progress ring, Strict Shield (`ShowWindow SW_MINIMIZE`) vs. Flexible soft-block reminders, post-focus break timer, focus history, and daily streaks.
- **Usage Limits**: Daily application budgets with 75%/90%/100% notifications, `+15m Extra` time allowance, automatic daily resets, and Milestone 4-ready website limit entries.
- **Break Reminders**: Active-time-only reminders (Eye Care 20m, Movement 60m, Hydration 45m, Long Session 90m, plus custom rules) with Windows notifications and Snooze/Complete/Dismiss actions.
- **Documentation**: See [Documentation/Milestone3.md](Documentation/Milestone3.md).

## Milestone 4 Status (Implemented)

- **Chrome & Edge Extension**: Manifest V3 companion in `MindTrack.BrowserExtension/` tracking only active focused non-incognito domain time and visit counts locally.
- **Secure Local Bridge**: Native Messaging host (`MindTrack.NativeHost.exe`) communicating over a current-user ACL Windows Named Pipe (`BrowserBridgeServer`).
- **Website Management & Limits**: Dedicated `Websites` view with setup guide, category editing, exclusions, live website daily limits (75%/90%/100% + extra time), and Strict Focus website blocking.
- **Documentation**: See [Documentation/Milestone4.md](Documentation/Milestone4.md).

## Milestone 5 Status (Implemented)

- **Digital Wellbeing Score (0–100)**: Transparent 5-factor scoring, day-over-day explanations, 7-day average, and 30-day LiveCharts2 score trend.
- **Smart Insights & Predictive Analytics**: Recorded behavioral observations plus baseline-gated daily/weekly estimates clearly labeled as forecasts.
- **Sleep & Digital Routines**: Configurable bedtime/wake-up schedule, late-night tracking, consistency score, and non-intrusive bedtime reminders.
- **Optional Gamification**: Toggleable streaks, weekly focus challenge, and 5 database-backed achievement milestones.
- **Documentation**: See [Documentation/Milestone5.md](Documentation/Milestone5.md).

## Milestone 6 Status (Implemented)

- **Data Retention & About**: Automatic startup retention pruning (`30d–365d` or indefinite) and direct Privacy/License/Changelog actions in Settings.
- **Public Release & Packaging**: MIT [LICENSE](LICENSE), [PRIVACY.md](PRIVACY.md), [CONTRIBUTING.md](CONTRIBUTING.md), [CHANGELOG.md](CHANGELOG.md), Inno Setup installer script ([Installer/MindTrack.iss](Installer/MindTrack.iss)), and automated portable ZIP packager ([Installer/Build-Release.ps1](Installer/Build-Release.ps1)).
- **Documentation**: See [Documentation/Milestone6.md](Documentation/Milestone6.md).

## Supported Systems & Release Packaging

- **Supported Operating Systems**: Windows 10 (version 1809+) and Windows 11 (x64). Responsive layout supporting displays from 1366×768 up to 2560×1440 across standard Windows DPI scaling (100%–200%).
- **Version & Code Signing**: Single source-of-truth version (`0.1.0`) is defined in [Directory.Build.props](Directory.Build.props) (`MindTrackVersion`) and propagated automatically to all assemblies, `MindTrack.NativeHost`, the portable ZIP, manifest JSON, and `MindTrack.iss`. Production releases in [Installer/Build-Release.ps1](Installer/Build-Release.ps1) **require** valid Authenticode signing credentials via `MINDTRACK_SIGN_CERT_THUMBPRINT` (Windows Cert Store) or `MINDTRACK_SIGN_PFX_PATH` + `MINDTRACK_SIGN_PFX_PASSWORD` and verify both signature chain and expected signer certificate identity. For local development/testing only, pass `-AllowUnsignedDevelopmentBuild` (which clearly marks artifacts and manifests as `UNSIGNED-DEV` and never runs if signing credentials fail).

```powershell
# Production release (Authenticode certificate required; fails if missing or invalid)
powershell -ExecutionPolicy Bypass -File .\Installer\Build-Release.ps1 -Version 0.1.0

# Development-only unsigned build (explicit opt-in; outputs are tagged UNSIGNED-DEV)
powershell -ExecutionPolicy Bypass -File .\Installer\Build-Release.ps1 -Version 0.1.0 -AllowUnsignedDevelopmentBuild
```

## Troubleshooting & Known Limitations

- **Diagnostic Logs**: Open **Settings -> Open Diagnostic Logs** (or check `%LocalAppData%\MindTrack\logs\mindtrack.log`) for sanitized, size-rotated local diagnostics.
- **Website Tracking Setup (Experimental)**: Browser tracking supports Google Chrome and Microsoft Edge only and currently requires Native Messaging registration (click **Register Browser Bridge** on the **Websites** page) plus loading `MindTrack.BrowserExtension` in Developer Mode until store listings are published.
- **UIPI Elevation Restriction**: Windows prevents non-elevated applications from enforcing Strict Focus minimize (`ShowWindow`) on elevated administrator windows; non-elevated targets minimize normally.

## Building

> Note: `Directory.Build.props` targets `net10.0-windows` (`net10.0` for Core and Data/Intelligence libraries) using the .NET 10 SDK.

```powershell
dotnet restore MindTrack.sln
dotnet build MindTrack.sln
dotnet test MindTrack.Tests\MindTrack.Tests.csproj
```
