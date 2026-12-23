# MindTrack Browser Extension (Chrome & Microsoft Edge)

Manifest V3 companion extension that tracks active focused website domain time privately using event-driven checkpoints and enforces Strict Focus website blocks locally via Native Messaging (`com.mindtrack.bridge`).

## Installation

1. Open MindTrack Desktop, go to **Websites**, and click **Register Browser Bridge**.
2. In **Google Chrome** (`chrome://extensions`) or **Microsoft Edge** (`edge://extensions`), enable **Developer mode**.
3. Click **Load unpacked** and select this `MindTrack.BrowserExtension` folder.

## Extension Permissions Explained

- `tabs`: Reads only `tab.url` of the active tab in the focused non-incognito window to extract its hostname (`github.com`). Full paths and query strings are discarded immediately.
- `idle`: Detects browser idle/lock transitions via `chrome.idle` so away time is not counted as browsing.
- `nativeMessaging`: Communicates strictly locally with `MindTrack.NativeHost.exe` (`com.mindtrack.bridge`) over a current-user Named Pipe.
- `alarms`: Schedules a 1-minute MV3 reconciliation alarm (`mindtrackReconcile`) without keeping a continuous `setInterval` loop alive.
- `storage`: Persists minimal local checkpoint state (`activeSession` domain + start timestamp) in `chrome.storage.local` so service worker suspension never loses or double-counts active time.

## Privacy Guarantees

- Only tracks the active tab's normalized hostname (`youtube.com`, `github.com`, etc.) when the browser window is focused and not minimized.
- Ignores background tabs, incognito tabs, and internal browser URLs (`chrome://`, `edge://`, `file://`).
- Never reads page contents, form inputs, passwords, search queries, or full URLs.
