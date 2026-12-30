# TYME

**Understand your time. Take control of your day.**

TYME is a local-first Windows digital wellbeing application that helps you understand how you spend your time, stay focused during deep work, set healthy daily limits, and build better digital habits—without cloud accounts, subscriptions, or background telemetry. Built natively for Windows 10 and Windows 11 with C#, .NET 10, WPF, SQLite, and Win32 APIs.

> **Compatibility note:** TYME was previously developed under the name **MindTrack**. To guarantee seamless upgrades without data loss, internal technical identifiers—including `%LocalAppData%\MindTrack\mindtrack.db`, `MindTrack.NativeHost.exe`, `com.mindtrack.bridge`, Inno Setup `AppId`, and solution/project names—are intentionally preserved.

---

## Download TYME

- **Latest Release Page:** [TYME v0.1.0 Release Notes](https://github.com/dev-w-ved/MindTrack/releases/tag/v0.1.0)
- **Direct Portable Download:** [`TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip) (`70.5 MB` / `73,922,627` bytes)
- **Integrity Verification:** [`TYME-v0.1.0-UNSIGNED-DEV-SHA256SUMS.txt`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-UNSIGNED-DEV-SHA256SUMS.txt) · [`TYME-v0.1.0-UNSIGNED-DEV-manifest.json`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-UNSIGNED-DEV-manifest.json)

| Property | Current Details |
| :--- | :--- |
| **Current Version** | `0.1.0` |
| **Release Status** | Pre-release / **Unsigned Beta** |
| **Supported Platform** | Windows 10 (`1809+`) & Windows 11 (`win-x64`) |
| **Distribution Format** | Portable ZIP (self-contained `.NET 10` runtime included; no `.exe` setup binary is published in `v0.1.0`) |

> **Unsigned Beta & Windows SmartScreen Disclosure:** The current `v0.1.0` binaries are **not Authenticode-signed**. Windows SmartScreen may display an **"Unknown Publisher"** warning on first launch until a trusted code-signing certificate is configured for a future release. If you want to inspect or compile the code yourself, see [Building from Source](#building-from-source) below rather than trusting unsigned binaries blindly.

---

## Application Screenshots

Genuine screenshots captured directly from TYME running natively on Windows in Obsidian Dark (`#101010` / `#C4F06A`) and Warm Stone Light themes:

| Overview Dashboard (Obsidian Dark) | Overview Dashboard (Warm Stone Light) |
| :---: | :---: |
| ![TYME Overview Dashboard in Obsidian Dark theme](website/public/screenshots/overview-dark.png) | ![TYME Overview Dashboard in Warm Stone Light theme](website/public/screenshots/overview-light.png) |

| Analytics & Reports (7-Day View) | Focus Mode (Countdown & Blocking) |
| :---: | :---: |
| ![TYME Analytics and Reports view with trends and category chart](website/public/screenshots/screentime-dark.png) | ![TYME Focus Mode timer and application blocklist](website/public/screenshots/focus-dark.png) |

| Websites Companion (Experimental) | Insights & Wellbeing (Warm Stone Light) |
| :---: | :---: |
| ![TYME Websites view for Chrome and Edge tracking](website/public/screenshots/websites-dark.png) | ![TYME Insights and Digital Wellbeing Score view](website/public/screenshots/insights-light.png) |

---

## Features

### Screen-Time Tracking
- Automatically tracks foreground desktop applications while distinguishing active usage from away/idle time.
- Respects media playback, fullscreen viewing, and controller activity cleanly without inflating passive idle hours.
- Splits usage accurately across clock-hour and midnight boundaries, with instant system-tray pause/resume controls.

### Application Management
- Searchable application directory with Today, 7-day, and 30-day totals, daily averages, launch counts, and longest uninterrupted sessions.
- Categorize apps (Productive, Education, Communication, Entertainment, Neutral, Social, Gaming) or exclude specific apps from tracking.
- View a 14-day per-application activity trend alongside each executable's real icon and path.

### Website Tracking *(Experimental · Chrome & Edge)*
- Optional local companion for Google Chrome and Microsoft Edge showing daily domain time, visit counts, and custom categories.
- Tracks focused non-incognito domain names only—never full URLs, query parameters, search text, or page contents.
- Supports custom domain exclusions and daily limits directly inside the **Websites** workspace.

### Focus Mode
- Choose preset (`15m`, `25m`, `45m`, `60m`) or custom countdown timers with an intentional focus objective and optional post-focus break.
- Pick **Strict Shield** (minimizes blocked desktop apps and redirects blocked sites) or **Flexible Mode** (non-intrusive reminder notifications).
- Tracks daily completion streaks and recovers active focus state safely if closed unexpectedly.

### Daily Usage Limits
- Configure daily active time budgets for individual applications or websites.
- Receive progressive alerts at **75%**, **90%**, and **100%** of your daily budget, with an optional **+15m Extra** allowance when needed.
- Budgets reset automatically at midnight in your local time zone.

### Break Reminders
- Active-time-only reminders (Eye Care 20m, Movement 60m, Hydration 45m, Long Session 90m, plus custom intervals) that pause when you step away.
- Quick **Complete**, **Snooze 5m**, and **Dismiss** actions from in-app toasts or tray notifications.

### Wellbeing Insights
- Transparent `0–100` **Digital Wellbeing Score** weighted across Goal Adherence, Productive Balance, Focus Sessions, Break Consistency, and Routine Balance.
- Data-backed Smart Insights highlighting top applications, peak activity hours, switching frequency, and day-over-day shifts.
- Baseline-gated trend forecasts (only computed once 3+ days of history exist and clearly marked as estimates).

### Sleep Routines
- Set custom bedtime and wake-up schedules with late-night screen-time monitoring and gentle bedtime notifications.
- Contributes to your daily Routine Balance score without forcing shutdowns or locking your computer.

### Reports and Exports
- Filter screen time across **Today**, **Last 7 Days**, **Last 30 Days**, or any **Custom Date Range**.
- Inspect ranked application usage, category breakdowns, and chronological session timelines.
- Export clean **UTF-8 CSV** and multi-page **vector PDF** reports offline anytime.

### Privacy and Local Storage
- Works 100% locally with zero user accounts, cloud sync, analytics SDKs, screenshots, or keylogging.
- Manage automatic data retention (`30d–365d` or keep indefinitely), create/restore SQLite backups, clear website history separately, or delete all usage history.

---

## Privacy and Security

All telemetry stays on your Windows machine. For complete details, read [PRIVACY.md](PRIVACY.md).

- **Local Storage:** History and preferences are saved in `%LocalAppData%\MindTrack\mindtrack.db` (SQLite WAL mode) alongside atomic generation-based crash-recovery journals under user-scoped Windows profile ACLs. The SQLite file itself is **unencrypted at rest** so backups and crash recovery stay portable without third-party SQLCipher dependencies.
- **Browser IPC Security:** The Chrome/Edge extension communicates with `MindTrack.NativeHost.exe` over a current-user ACL Windows Named Pipe using a **Protocol v2 HMAC-SHA256** challenge-response handshake backed by a **Windows DPAPI** protected per-user key (`ipc-secret.key`), strictly increasing sequence numbers, and client PID/path checks.
- **Sanitized Diagnostics:** Rotating `2 MB` logs redact `http://`, `https://`, `file://` URLs, `C:\Users\<name>` paths, UNC shares, tokens, and secrets before writing to disk.

---

## Installation Instructions

1. Download [`TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip) from the [v0.1.0 release page](https://github.com/dev-w-ved/MindTrack/releases/tag/v0.1.0).
2. *(Optional, recommended)* Verify the archive SHA-256 hash against [`TYME-v0.1.0-UNSIGNED-DEV-SHA256SUMS.txt`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-UNSIGNED-DEV-SHA256SUMS.txt):
   ```powershell
   Get-FileHash .\TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip -Algorithm SHA256
   ```
3. Extract the entire ZIP archive to a permanent folder (for example, `C:\Apps\TYME`).
4. Double-click `MindTrack.exe`. Because `v0.1.0` is unsigned, Windows SmartScreen may ask for confirmation (`More info` → `Run anyway`).
5. Review and accept the local tracking notice on first launch, and optionally enable **"Launch TYME minimized to the system tray when you sign in"** in **Settings**.

---

## Browser Extension Setup

Website tracking in `v0.1.0` is **experimental** and supports Google Chrome and Microsoft Edge via the unpacked Manifest V3 extension included in `MindTrack.BrowserExtension\`:

1. Open TYME, navigate to **Websites**, and click **Register Browser Bridge** (registers the Native Messaging manifest in `HKCU` for Chrome and Edge).
2. Open `chrome://extensions` (Chrome) or `edge://extensions` (Edge) and enable **Developer mode**.
3. Click **Load unpacked** and select the `MindTrack.BrowserExtension` folder inside your extracted TYME directory (or source checkout).

See [MindTrack.BrowserExtension/README.md](MindTrack.BrowserExtension/README.md) for permission details.

---

## Supported Windows Versions

- **Operating System:** Windows 10 (version 1809 or newer) and Windows 11 (`64-bit / x64`).
- **Display & Scaling:** Tested from `1366×768` up to `2560×1440` across standard `100%`–`200%` Windows DPI scaling.
- **Runtime:** Portable releases bundle the `.NET 10` desktop runtime (`self-contained`). Source builds require the `.NET 10 SDK`.

---

## Technical Architecture

TYME follows a modular layered architecture separating tracking, persistence, analytics, native messaging, and UI:

| Component | Responsibility |
| :--- | :--- |
| `MindTrack.Core` | Domain models, repository/service interfaces, `AppCategorizer`, `WebsiteCategorizer`, `DurationFormatter` |
| `MindTrack.Data` | SQLite WAL initialization, schema migrations (`DatabaseMigrator`), atomic backups, CSV sanitizer, repositories |
| `MindTrack.Tracking` | Win32 `SetWinEventHook` + `GetLastInputInfo` + `WTSRegisterSessionNotification` + `WM_POWERBROADCAST`, monotonic `UsageTrackingEngine`, generation-based `SessionRecoveryJournal`, Focus blocking, Wellbeing monitor, Protocol v2 `BrowserBridgeServer` |
| `MindTrack.Intelligence` | Multi-day analytics, dependency-free CSV & PDF 1.4 exporters (`ReportExporter`), Wellbeing Score, Smart Insights, baseline-gated forecasting, Gamification |
| `MindTrack.NativeHost` | Native Messaging stdio executable bridging Chrome/Edge to TYME's current-user Named Pipe |
| `MindTrack.App` | WPF MVVM desktop application featuring Obsidian Dark (`#101010` / `#C4F06A`) & Warm Stone Light themes, LiveCharts2 charts, and Win32 system tray |
| `MindTrack.BrowserExtension` | Chrome & Edge Manifest V3 extension (`tabs`, `idle`, `nativeMessaging`, `alarms`, `storage`) |
| `MindTrack.Tests` | Comprehensive xUnit unit and integration regression suite |
| `Installer/` | Inno Setup 6 script (`MindTrack.iss`) and release automation script (`Build-Release.ps1`) |
| `website/` | Official TYME static showcase site (React 19, TypeScript, Vite 6, Tailwind CSS v4, Cloudflare Pages ready) |

Deeper architecture details live in [Documentation/README.md](Documentation/README.md) and [Documentation/DesignSystem.md](Documentation/DesignSystem.md).

---

## Building from Source

### Desktop Application & Tests

Requires the **.NET 10 SDK** on Windows (`Directory.Build.props` targets `net10.0-windows` / `net10.0`):

```powershell
dotnet restore MindTrack.sln
dotnet build MindTrack.sln -c Debug
dotnet build MindTrack.sln -c Release
dotnet test MindTrack.Tests\MindTrack.Tests.csproj -c Release
```

### Release Packaging (`Installer/Build-Release.ps1`)

Single source-of-truth versioning (`0.1.0`) is defined in [Directory.Build.props](Directory.Build.props). By default, release packaging requires valid Authenticode code-signing credentials (`MINDTRACK_SIGN_CERT_THUMBPRINT` or `MINDTRACK_SIGN_PFX_PATH` + `MINDTRACK_SIGN_PFX_PASSWORD`). For local development testing only, `-AllowUnsignedDevelopmentBuild` produces explicitly labeled `UNSIGNED-DEV` outputs:

```powershell
# Production release (Authenticode certificate required; fails if missing or invalid)
powershell -ExecutionPolicy Bypass -File .\Installer\Build-Release.ps1 -Version 0.1.0

# Development-only unsigned build (explicit opt-in; outputs are tagged UNSIGNED-DEV)
powershell -ExecutionPolicy Bypass -File .\Installer\Build-Release.ps1 -Version 0.1.0 -AllowUnsignedDevelopmentBuild
```

### Official Website (`website/`)

Requires Node.js 20+:

```powershell
cd website
npm ci
npm run build
```

Deployable directly to Cloudflare Pages (`Root directory: website`, `Build command: npm run build`, `Output directory: dist`). See [website/README.md](website/README.md).

---

## Project Documentation

| Document | Purpose |
| :--- | :--- |
| [PRIVACY.md](PRIVACY.md) | Privacy architecture, local SQLite storage, DPAPI IPC, redaction, and deletion controls |
| [CHANGELOG.md](CHANGELOG.md) | Version history and production-hardening changes |
| [CONTRIBUTING.md](CONTRIBUTING.md) | Architecture summary, build/test commands, and contribution standards |
| [LICENSE](LICENSE) | MIT License (`Copyright (c) 2026 TYME Contributors`) |
| [Documentation/DesignSystem.md](Documentation/DesignSystem.md) | Obsidian Dark (`#101010` / `#C4F06A`) & Warm Stone Light UI tokens and chart design |
| [Documentation/README.md](Documentation/README.md) | Documentation index linking [historical Milestone 1–6 engineering notes](Documentation/DevelopmentHistory/Milestone1.md) |
| [Installer/README.md](Installer/README.md) | Inno Setup 6 and `Build-Release.ps1` packaging notes |
| [MindTrack.BrowserExtension/README.md](MindTrack.BrowserExtension/README.md) | Chrome & Edge extension installation and permissions |
| [website/README.md](website/README.md) | Website build, SEO plugin, and Cloudflare Pages / static hosting guide |

---

## Troubleshooting and Known Limitations

- **Windows SmartScreen Warning (`v0.1.0`):** Because `v0.1.0` is an unsigned pre-release beta, SmartScreen may warn on first run. Always download exclusively from [GitHub Releases](https://github.com/dev-w-ved/MindTrack/releases/tag/v0.1.0) and verify hashes against `SHA256SUMS.txt`.
- **Browser Extension Developer Mode:** Website tracking is experimental and requires manual unpacked extension installation in Chrome/Edge Developer Mode until store listings are published.
- **UIPI Elevation Restriction:** When TYME runs non-elevated (standard user privileges), Windows User Interface Privilege Isolation (UIPI) prevents `ShowWindow` Strict Focus minimization on elevated administrator windows; standard desktop windows minimize normally.
- **Diagnostic Logs:** Open **Settings → Open Diagnostic Logs** (or inspect `%LocalAppData%\MindTrack\logs\mindtrack.log`) for sanitized, rotating local diagnostics.

---

## Contributing

Contributions, bug reports, and architecture feedback are welcome. Please read [CONTRIBUTING.md](CONTRIBUTING.md) first, ensure changes respect strict local-first privacy with zero fabricated analytics, and verify the full `MindTrack.Tests` suite passes in Debug and Release.

---

## License

Released under the [MIT License](LICENSE) (`Copyright (c) 2026 TYME Contributors`).
