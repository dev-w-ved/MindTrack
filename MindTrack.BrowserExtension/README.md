# MindTrack Browser Extension (Chrome & Microsoft Edge)

Manifest V3 companion extension that tracks active browsing domain time privately and enforces Strict Focus website blocks locally via Native Messaging (`com.mindtrack.bridge`).

## Installation

1. Open MindTrack Desktop, go to **Websites**, and click **Register Browser Bridge** (or leave **Enable Website Tracking** turned on).
2. In **Google Chrome** (`chrome://extensions`) or **Microsoft Edge** (`edge://extensions`), enable **Developer mode**.
3. Click **Load unpacked** and select this `MindTrack.BrowserExtension` folder.

## Privacy Guarantees

- Only tracks the active tab's normalized hostname (`youtube.com`, `github.com`, etc.) when the browser window is focused and you are active.
- Ignores background tabs, incognito tabs, and internal browser URLs (`chrome://`, `edge://`, `file://`).
- Never reads page contents, form inputs, passwords, or full URLs/query parameters.
