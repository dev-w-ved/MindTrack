# MindTrack Privacy Policy

MindTrack is built with a strict **local-first, privacy-first architecture**.

## What MindTrack Collects Locally
- **Application Usage**: Executable filename, application display name, active duration, idle duration, and session timestamps stored exclusively in `%LocalAppData%\MindTrack\mindtrack.db`.
- **Optional Website Tracking**: When enabled by the user and connected via the Chrome/Edge extension, MindTrack records only the active focused non-incognito domain name (e.g., `github.com`), active duration, and visit counts.

## What MindTrack Never Collects
- Zero keystroke logging.
- Zero screenshots or screen recording.
- Zero microphone or camera access.
- Zero passwords, form inputs, full URLs, query strings, or page contents.
- Zero background telemetry, analytics pings, or mandatory cloud accounts.

## Local Diagnostics & Corruption Safety
- Structured diagnostic logs are stored strictly locally in `%LocalAppData%\MindTrack\logs\mindtrack.log` (automatically rotated at 2 MB) with `http://` and `https://` URLs redacted before write.
- If SQLite integrity verification (`PRAGMA quick_check`) detects database corruption at startup, MindTrack preserves the original file (`mindtrack.corrupt.<timestamp>.db`) rather than deleting history and restores from the latest verified backup when available.

## Local Browser Communication
The Chrome/Microsoft Edge companion extension communicates with MindTrack exclusively via Chrome/Edge Native Messaging (`MindTrack.NativeHost.exe`) and a current-user ACL-restricted Windows Named Pipe (`MindTrack_BrowserBridge_<User>`), with no open network ports.

## User Control & Data Deletion
You can export your data (CSV or PDF), configure automatic retention pruning (`30–365` days), back up your SQLite database, clear recorded website history separately, or permanently delete all recorded usage history directly from **Settings**.
