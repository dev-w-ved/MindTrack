const NATIVE_HOST = "com.mindtrack.bridge";
const HEARTBEAT_INTERVAL_SEC = 5;

let lastTrackedDomain = "";
let lastTickMs = Date.now();
let blockedDomains = [];
let limitReachedDomains = [];

function detectBrowserName() {
  const ua = navigator.userAgent || "";
  if (ua.includes("Edg/")) return "Microsoft Edge";
  if (ua.includes("Chrome/")) return "Google Chrome";
  return "Chromium";
}

function extractSafeDomain(rawUrl) {
  if (!rawUrl || typeof rawUrl !== "string") return "";
  try {
    const parsed = new URL(rawUrl);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
      return "";
    }
    let host = (parsed.hostname || "").toLowerCase();
    if (host.startsWith("www.")) host = host.slice(4);
    return host;
  } catch {
    return "";
  }
}

function domainMatchesList(domain, list) {
  if (!domain || !Array.isArray(list) || list.length === 0) return false;
  return list.some((entry) => {
    const clean = (entry || "").toLowerCase().trim();
    return clean && (domain === clean || domain.endsWith("." + clean));
  });
}

async function sendNative(payload) {
  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(NATIVE_HOST, payload, (response) => {
        if (chrome.runtime.lastError || !response) {
          resolve({
            ok: false,
            reason: chrome.runtime.lastError ? chrome.runtime.lastError.message : "no_response",
            websiteTrackingEnabled: false,
            blockedDomains: [],
            limitReachedDomains: []
          });
          return;
        }
        resolve(response);
      });
    } catch (err) {
      resolve({ ok: false, reason: String(err), websiteTrackingEnabled: false, blockedDomains: [], limitReachedDomains: [] });
    }
  });
}

async function tick() {
  const now = Date.now();
  const elapsedSec = Math.max(1, Math.min(10, Math.round((now - lastTickMs) / 1000)));
  lastTickMs = now;

  let activeTab = null;
  let windowFocused = false;
  try {
    const win = await chrome.windows.getLastFocused({ populate: true });
    windowFocused = Boolean(win && win.focused);
    if (win && Array.isArray(win.tabs)) {
      activeTab = win.tabs.find((t) => t.active) || null;
    }
  } catch {
    windowFocused = false;
  }

  const idleState = await new Promise((resolve) => {
    chrome.idle.queryState(60, (state) => resolve(state || "active"));
  });

  const isIncognito = Boolean(activeTab && activeTab.incognito);
  const currentDomain = windowFocused && idleState === "active" && !isIncognito && activeTab
    ? extractSafeDomain(activeTab.url)
    : "";

  let visitDelta = 0;
  if (currentDomain && currentDomain !== lastTrackedDomain) {
    visitDelta = 1;
    lastTrackedDomain = currentDomain;
  } else if (!currentDomain) {
    lastTrackedDomain = "";
  }

  const payload = {
    type: currentDomain ? "heartbeat" : "status",
    domain: currentDomain,
    browser: detectBrowserName(),
    activeSeconds: currentDomain ? elapsedSec : 0,
    visitDelta
  };

  const resp = await sendNative(payload);
  blockedDomains = Array.isArray(resp.blockedDomains) ? resp.blockedDomains : [];
  limitReachedDomains = Array.isArray(resp.limitReachedDomains) ? resp.limitReachedDomains : [];

  if (currentDomain && activeTab && activeTab.id && domainMatchesList(currentDomain, blockedDomains)) {
    const blockedUrl = chrome.runtime.getURL(`blocked.html?domain=${encodeURIComponent(currentDomain)}`);
    try {
      await chrome.tabs.update(activeTab.id, { url: blockedUrl });
    } catch {
      // Tab may have closed before redirect.
    }
  }

  await chrome.storage.local.set({
    connected: Boolean(resp.ok),
    websiteTrackingEnabled: Boolean(resp.websiteTrackingEnabled),
    isPaused: Boolean(resp.isPaused),
    lastDomain: currentDomain || "",
    lastUpdatedUtc: new Date().toISOString(),
    reason: resp.reason || ""
  });
}

chrome.runtime.onInstalled.addListener(() => {
  chrome.alarms.create("mindtrackKeepAlive", { periodInMinutes: 1 });
  tick();
});

chrome.runtime.onStartup.addListener(() => {
  chrome.alarms.create("mindtrackKeepAlive", { periodInMinutes: 1 });
  tick();
});

chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === "mindtrackKeepAlive") tick();
});

chrome.tabs.onActivated.addListener(() => {
  tick();
});

chrome.windows.onFocusChanged.addListener(() => {
  tick();
});

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg && msg.type === "set_enabled") {
    sendNative({ type: "set_enabled", enabled: Boolean(msg.enabled), browser: detectBrowserName() })
      .then((resp) => {
        chrome.storage.local.set({
          connected: Boolean(resp.ok),
          websiteTrackingEnabled: Boolean(resp.websiteTrackingEnabled)
        });
        sendResponse(resp);
      });
    return true;
  }
  return false;
});

setInterval(tick, HEARTBEAT_INTERVAL_SEC * 1000);
