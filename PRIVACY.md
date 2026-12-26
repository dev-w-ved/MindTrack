# MindTrack Privacy Policy

MindTrack is built with a strict **local-first, privacy-first architecture**.

## What MindTrack Collects Locally
- **Application Usage**: Executable filename, application display name, active duration, idle duration, and session timestamps stored exclusively in `%LocalAppData%\MindTrack\mindtrack.db` (unencrypted SQLite under your Windows user profile; encryption trade-off documented in the codebase so existing databases and local backups remain portable without external SQLCipher dependencies). Tracking begins only after explicit first-run consent.
- **Inactivity & Media Awareness**: Uses local Windows APIs (`GetLastInputInfo`, XInput gamepad packet counters, fullscreen state, and foreground WASAPI active audio session peak booleans) strictly to determine whether you are idle. Zero audio streams, keystrokes, or screen pixels are recorded. If the Windows input idle probe fails, MindTrack conservatively marks state as `Unknown` and pauses active counting rather than guessing user presence.
- **Optional Website Tracking (Experimental)**: When enabled by the user and connected via the Chrome/Edge extension (currently Developer Mode unpacked load), MindTrack records only the active focused non-incognito domain name (e.g., `github.com`), active duration, and visit counts. Status pings omit domain names when website tracking is disabled.

## What MindTrack Never Collects
- Zero keystroke logging.
- Zero screenshots or screen recording.
- Zero microphone or camera access, webcam presence detection, or gaze estimation.
- Zero passwords, form inputs, full URLs, query strings, or page contents.
- Zero background telemetry, analytics pings, or mandatory cloud accounts.

## Local Diagnostics & Corruption Safety
- Structured diagnostic logs are stored strictly locally in `%LocalAppData%\MindTrack\logs\mindtrack.log` (automatically rotated at 2 MB) with `http://`, `https://`, `file://` URIs, Windows `C:\Users\<name>` directories, UNC `\\host\share` paths, `Bearer` tokens, and `password`/`token`/`secret`/`api_key`/`objective` values redacted before write.
- If SQLite integrity verification (`PRAGMA quick_check`) detects database corruption at startup, MindTrack preserves the original file (`mindtrack.corrupt.<timestamp>.db`) rather than deleting history and restores from the latest verified backup when available. Automated backups verify integrity before committing and prune older rolling backups (retaining the latest 7 daily and 5 pre-restore snapshots).

## Local Browser Communication
The Chrome/Microsoft Edge companion extension communicates with MindTrack exclusively via Chrome/Edge Native Messaging (`MindTrack.NativeHost.exe`) and a current-user ACL-restricted Windows Named Pipe (`MindTrack_BrowserBridge_<User>`), with no open network ports.

## User Control & Data Deletion
You can export your usage history (`CSV` from Settings or `CSV`/`PDF` from Screen Time), restore a local backup, configure automatic retention pruning (`30–365` days, covering application/website usage, focus sessions, break history, wellbeing scores, and orphaned app/domain metadata), clear recorded website domains & history separately, or permanently delete all recorded usage history directly from **Settings**:
- **Clear Website History**: Permanently deletes recorded website domains, daily domain summaries, and hourly website sessions from SQLite (plus rolling/pre-restore backups if explicitly requested).
- **Delete Usage History**: Permanently deletes recorded application names/history, website domains/history, focus sessions, break logs, wellbeing scores, resets achievement progress, checkpoints/vacuums the SQLite WAL, and removes `.corrupt.*` copies and pending recovery journals. Rolling backups, pre-restore snapshots (`%LocalAppData%\MindTrack\backups\`), and custom usage limits are preserved unless you explicitly check the options to remove them too (any partial file-deletion error due to OS locks is explicitly reported).
