# MindTrack Privacy Policy

MindTrack is built with a strict **local-first, privacy-first architecture**.

## What MindTrack Collects Locally
- **Application Usage**: Executable filename, application display name, active duration, idle duration, and session timestamps stored exclusively in `%LocalAppData%\MindTrack\mindtrack.db` (unencrypted SQLite under your local Windows profile; tracking begins only after explicit first-run consent).
- **Inactivity & Media Awareness**: Uses local Windows APIs (`GetLastInputInfo`, XInput gamepad packet counters, fullscreen state, and foreground WASAPI active audio session peak booleans) strictly to determine whether you are idle. Zero audio streams, keystrokes, or screen pixels are recorded.
- **Optional Website Tracking**: When enabled by the user and connected via the Chrome/Edge extension, MindTrack records only the active focused non-incognito domain name (e.g., `github.com`), active duration, and visit counts.

## What MindTrack Never Collects
- Zero keystroke logging.
- Zero screenshots or screen recording.
- Zero microphone or camera access.
- Zero passwords, form inputs, full URLs, query strings, or page contents.
- Zero background telemetry, analytics pings, or mandatory cloud accounts.

## Local Diagnostics & Corruption Safety
- Structured diagnostic logs are stored strictly locally in `%LocalAppData%\MindTrack\logs\mindtrack.log` (automatically rotated at 2 MB) with `http://`/`https://` URLs, `file://` URIs, Windows user-profile directory prefixes (`C:\Users\<user>`), and `password`/`secret`/`token`/`api_key` key-value pairs redacted before write.
- Automatic SQLite backups retain up to the 7 most recent daily backups (`mindtrack-backup-*.db`) and 5 most recent pre-restore backups (`mindtrack-pre-restore-*.db`) and are integrity-checked (`PRAGMA quick_check`) before replacing backup files.
- If SQLite integrity verification (`PRAGMA quick_check`) detects database corruption at startup, MindTrack preserves the original file (`mindtrack.corrupt.<timestamp>.db`) rather than deleting history and restores from the latest verified backup when available.

## Local Browser Communication
The Chrome/Microsoft Edge companion extension (currently **Experimental — Developer Mode**) communicates with MindTrack exclusively via Chrome/Edge Native Messaging (`MindTrack.NativeHost.exe`) and a current-user ACL-restricted Windows Named Pipe (`MindTrack_BrowserBridge_<User>`), with no open network ports. Status checks omit the active domain, and clearing website history advances a local generation counter so offline queued domains (`pendingHeartbeats`) cannot be re-inserted when the bridge reconnects.

## User Control & Data Deletion
You can export your usage history (`CSV` from Settings or `CSV`/`PDF` from Screen Time), restore a local backup (with two-step confirmation, paused tracking, automatic pre-restore backup, and atomic file swap), configure automatic retention pruning (`30–365` days), clear recorded website domains & history separately, or permanently delete all recorded usage history directly from **Settings**:
- **Clear Website History**: Permanently deletes recorded website domains, daily domain summaries, and hourly website sessions from SQLite (and optionally deletes saved `mindtrack-backup-*.db` backup files when the backup-deletion option is checked).
- **Delete Usage History**: Permanently deletes recorded application names/history, website domains/history, focus sessions, break logs, wellbeing scores, resets achievement progress, checkpoints/vacuums the SQLite WAL, and removes `.corrupt.*` recovery copies. Automatic database backup files (`%LocalAppData%\MindTrack\backups\`) and custom usage limits are preserved unless you explicitly check the options to remove them too.
