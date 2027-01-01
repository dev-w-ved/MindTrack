<p align="center">
  <img src="MindTrack.App/Assets/Branding/tyme-mark.png" alt="TYME logo" width="96" height="96" />
</p>

<h1 align="center">TYME</h1>

<p align="center">
  <strong>Understand your time. Take control of your day.</strong>
</p>

<p align="center">
  <a href="https://tyme-website.pages.dev/">Official Website</a> ·
  <a href="https://github.com/dev-w-ved/MindTrack/releases/tag/v0.1.0">Download v0.1.0 Beta</a> ·
  <a href="https://github.com/dev-w-ved/MindTrack/discussions">Community</a> ·
  <a href="PRIVACY.md">Privacy Policy</a> ·
  <a href="Documentation/README.md">Documentation</a>
</p>

---

**TYME** is a local-first Windows digital wellbeing application that helps you understand how you spend your time, protect uninterrupted deep work, manage daily app and website limits, and build healthier habits—without cloud accounts, subscriptions, or background telemetry. Built natively for Windows 10 and Windows 11 with C#, .NET 10, WPF, SQLite, and Win32 APIs.

> **Compatibility note:** TYME was originally developed under the name **MindTrack**. To guarantee seamless upgrades without losing user history or breaking existing registrations, internal technical identifiers—including `%LocalAppData%\MindTrack\mindtrack.db`, `MindTrack.NativeHost.exe`, `com.mindtrack.bridge`, the Inno Setup `AppId`, and solution/project names—are intentionally preserved.

---

## Screenshots

Genuine captures of TYME running natively on Windows in Obsidian Dark (`#101010` / `#C4F06A`) and Warm Stone Light themes:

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

## Key Features

- **Screen-Time Tracking:** Tracks active foreground desktop usage while separating away/idle time cleanly; respects fullscreen apps, active media playback, and gamepad activity, and splits sessions accurately across clock-hour and midnight boundaries.
- **Application Management:** Searchable app directory showing Today, 7-day, and 30-day totals, daily averages, launch counts, longest sessions, custom categories, exclusions, and a 14-day trend chart.
- **Website Tracking *(Experimental · Chrome & Edge)*:** Optional local MV3 extension reporting active focused non-incognito domain names only (never full URLs, query strings, or page content) with daily summaries, categories, exclusions, and limits.
- **Focus Mode:** Timed focus sessions (`15m`, `25m`, `45m`, `60m`, or custom) with an intentional objective, optional post-focus break timer, daily streaks, and your choice of **Strict Shield** (minimizes blocked desktop apps and redirects blocked sites) or **Flexible Mode** reminders.
- **Daily Usage Limits:** Per-application and per-website daily active budgets with alerts at **75%**, **90%**, and **100%**, an optional **+15m Extra** grant, and automatic midnight resets.
- **Break Reminders:** Active-time-only reminders (Eye Care 20m, Movement 60m, Hydration 45m, Long Session 90m, and custom rules) with snooze, complete, and dismiss controls.
- **Wellbeing Insights & Sleep Routines:** Transparent `0–100` Digital Wellbeing Score across 5 factors, baseline-gated trend forecasts explicitly labeled as estimates, optional achievement milestones, and configurable bedtime/wake-up schedules with gentle reminders.
- **Reports & Exports:** Interactive `Today`, `Last 7 Days`, `Last 30 Days`, and `Custom Range` analytics with offline **UTF-8 CSV** and **vector PDF** exports.
- **Local-First Control:** Automatic retention pruning (`30d–365d` or indefinite), local SQLite backup/restore, separate website history clearing, and full usage history deletion.

---

## Supported Windows Versions

- **Operating System:** Windows 10 (version 1809 or newer) and Windows 11 (`x64`).
- **Display & Scaling:** Tested from `1366×768` to `2560×1440` across `100%`–`200%` Windows DPI scaling.

---

## Download Options

- **Official Website:** [https://tyme-website.pages.dev/](https://tyme-website.pages.dev/)
- **Release Page:** [TYME v0.1.0 Pre-release](https://github.com/dev-w-ved/MindTrack/releases/tag/v0.1.0)
- **Portable ZIP (Windows x64):** [`TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip) (`70.5 MB` / `73,922,627` bytes)
- **Verification Files:** [`TYME-v0.1.0-UNSIGNED-DEV-SHA256SUMS.txt`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-UNSIGNED-DEV-SHA256SUMS.txt) · [`TYME-v0.1.0-UNSIGNED-DEV-manifest.json`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-UNSIGNED-DEV-manifest.json)
- **Source Code:** Clone or browse [`dev-w-ved/MindTrack`](https://github.com/dev-w-ved/MindTrack) to audit or build locally.

| Package Variant | Availability in `v0.1.0` | Code Signed? | Notes |
| :--- | :--- | :--- | :--- |
| **Portable ZIP (`UNSIGNED-DEV`)** | **Published on GitHub Releases** | **No (Unsigned Beta)** | Ready-to-run self-contained folder; Windows SmartScreen may show an *Unknown Publisher* warning |
| **Signed Windows Installer (`.exe`)** | Not yet published in `v0.1.0` | Requires Code Signing Cert + Inno Setup 6 | Automated in [`Installer/MindTrack.iss`](Installer/MindTrack.iss) & [`Installer/Build-Release.ps1`](Installer/Build-Release.ps1) once a certificate is provisioned |
| **Unsigned Dev Build (local)** | Built from source with `-AllowUnsignedDevelopmentBuild` | **No** | Strictly for local developer testing; never distribute as signed production software |

---

## Installation Instructions

1. Download [`TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip) from the [`v0.1.0` release](https://github.com/dev-w-ved/MindTrack/releases/tag/v0.1.0).
2. *(Recommended)* Verify the SHA-256 hash against [`TYME-v0.1.0-UNSIGNED-DEV-SHA256SUMS.txt`](https://github.com/dev-w-ved/MindTrack/releases/download/v0.1.0/TYME-v0.1.0-UNSIGNED-DEV-SHA256SUMS.txt):
   ```powershell
   Get-FileHash .\TYME-v0.1.0-win-x64-portable-UNSIGNED-DEV.zip -Algorithm SHA256
   ```
3. Extract the entire archive into a permanent folder (for example, `C:\Apps\TYME`).
4. Run `MindTrack.exe`. Because `v0.1.0` is an unsigned beta release, Windows SmartScreen may prompt for confirmation (**More info → Run anyway**).
5. Review and accept the local tracking notice on first launch. You can enable **"Launch TYME minimized to the system tray when you sign in"** anytime in **Settings**.

> **Note on Uninstall & Upgrades:** Uninstalling or replacing an installation never deletes `%LocalAppData%\MindTrack\mindtrack.db` automatically. You stay in control of deleting history inside **Settings** or removing `%LocalAppData%\MindTrack\` manually.

---

## Browser Extension Installation

Website tracking in `v0.1.0` is **experimental** and supports Google Chrome and Microsoft Edge via the unpacked Manifest V3 companion in [`MindTrack.BrowserExtension/`](MindTrack.BrowserExtension/README.md):

1. Open TYME, go to **Websites**, and click **Register Browser Bridge** (writes `HKCU` Native Messaging registry entries for Chrome and Edge).
2. Open `chrome://extensions` (Chrome) or `edge://extensions` (Edge) and enable **Developer mode**.
3. Click **Load unpacked** and select the `MindTrack.BrowserExtension` folder inside your extracted TYME directory.

---

## Privacy and Security

Full details live in [PRIVACY.md](PRIVACY.md).

- **Local SQLite Storage (`%LocalAppData%\MindTrack\mindtrack.db`):** Tracking starts only after first-run consent. Data stays strictly on your device in WAL-mode SQLite alongside generation-based crash-recovery journals under user-profile-restricted Windows ACLs (`User`, `SYSTEM`, `Administrators`). **SQLite database files are unencrypted at rest** so backups and crash recovery remain portable without external SQLCipher dependencies.
- **Zero Telemetry or Invasive Capture:** No keylogging, screenshots, webcam/microphone access, full URL/query logging, or remote analytics telemetry. Diagnostic logs (`%LocalAppData%\MindTrack\logs\mindtrack.log`, 2 MB rotation) sanitize URLs, `file://` URIs, `C:\Users\<name>` paths, UNC paths, Bearer tokens, and secrets before disk write.
- **Authenticated Browser Bridge:** Chrome/Edge Native Messaging (`MindTrack.NativeHost.exe`) talks to TYME over a current-user ACL Windows Named Pipe protected with **Protocol v2 HMAC-SHA256** challenge-response authentication, replay sequence numbers, client PID/path verification, and a **Windows DPAPI** protected per-user key (`ipc-secret.key`).
- **Website Privacy:** [https://tyme-website.pages.dev/](https://tyme-website.pages.dev/) bundles self-hosted fonts and serves static content with zero analytics scripts, ad trackers, or behavior-tracking cookies (outbound requests occur only when you follow links to GitHub/downloads; Cloudflare Pages may record standard HTTP server access logs).

---

## System Requirements

- **Running Portable `v0.1.0`:** Windows 10 (`1809+`) or Windows 11 (`x64`) — `.NET 10` desktop runtime is bundled cleanly inside the Portable ZIP.
- **Building from Source:** Windows 10/11 (`x64`) with [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), plus [Node.js 20+](https://nodejs.org/) if building the companion website.

---

## Technology Stack

- **Desktop App:** C# (`latest`), `.NET 10` (`net10.0-windows` / `net10.0`), WPF (MVVM, Obsidian Dark `#101010` / `#C4F06A` & Warm Stone Light themes), LiveCharts2, `Microsoft.Data.Sqlite`, Win32 APIs (`SetWinEventHook`, `GetLastInputInfo`, `WTSRegisterSessionNotification`, `WM_POWERBROADCAST`, `Shell_NotifyIconW`).
- **Browser Companion:** Chrome & Edge Manifest V3 (`tabs`, `idle`, `nativeMessaging`, `alarms`, `storage`) + .NET 10 Native Messaging stdio host (`MindTrack.NativeHost`).
- **Testing & Packaging:** xUnit (`MindTrack.Tests`), PowerShell release packager (`Installer/Build-Release.ps1`), Inno Setup 6 (`Installer/MindTrack.iss`).
- **Website (`website/`):** React 19, TypeScript, Vite 6, Tailwind CSS v4, Lucide icons, self-hosted `@fontsource` fonts (Cloudflare Pages compatible).

---

## Build Instructions

```powershell
# Desktop solution (Debug / Release)
dotnet restore MindTrack.sln
dotnet build MindTrack.sln -c Release

# Release packaging (requires Authenticode certificate by default)
powershell -ExecutionPolicy Bypass -File .\Installer\Build-Release.ps1 -Version 0.1.0

# Explicit unsigned local development bundle (outputs tagged UNSIGNED-DEV)
powershell -ExecutionPolicy Bypass -File .\Installer\Build-Release.ps1 -Version 0.1.0 -AllowUnsignedDevelopmentBuild

# Website (optional)
cd website
npm ci
npm run typecheck
npm run build
```

See [Installer/README.md](Installer/README.md) for code-signing and Inno Setup 6 details.

---

## Testing Instructions

Close any running `MindTrack.exe` instance before rebuilding or running `Release` tests in-place:

```powershell
dotnet test MindTrack.Tests\MindTrack.Tests.csproj -c Release
```

---

## Contribution Instructions

Contributions, feedback, and bug reports are welcome. Join the conversation in [GitHub Discussions](https://github.com/dev-w-ved/MindTrack/discussions), review our [Code of Conduct](.github/CODE_OF_CONDUCT.md), and read [CONTRIBUTING.md](CONTRIBUTING.md) before opening pull requests. Please ensure changes respect strict local-first privacy, preserve legacy upgrade identifiers (`MindTrack` data paths, `AppId`, `com.mindtrack.bridge`), and verify `MindTrack.Tests` passes cleanly in `Release`.

---

## Documentation Links

| Document | Description |
| :--- | :--- |
| [PRIVACY.md](PRIVACY.md) | Privacy policy, local storage paths, IPC auth, redaction, and history deletion |
| [CHANGELOG.md](CHANGELOG.md) | Release history and hardening summary |
| [CONTRIBUTING.md](CONTRIBUTING.md) | Architecture overview, build/test steps, and contributor rules |
| [Documentation/DesignSystem.md](Documentation/DesignSystem.md) | UI color tokens (`#101010` / `#C4F06A`), typography, and chart guidelines |
| [Documentation/README.md](Documentation/README.md) | Index linking [historical Milestone 1–6 development records](Documentation/DevelopmentHistory/Milestone1.md) |
| [Installer/README.md](Installer/README.md) | Signing requirements, portable ZIP vs installer packaging, and Inno Setup 6 |
| [MindTrack.BrowserExtension/README.md](MindTrack.BrowserExtension/README.md) | Extension permissions, privacy scope, and unpacked installation |
| [website/README.md](website/README.md) | Static website development, SEO plugin, and Cloudflare Pages deployment |

---

## License

Released under the [MIT License](LICENSE) (`Copyright (c) 2026 TYME Contributors`).
