const NATIVE_HOST = "com.mindtrack.bridge";
const RECONCILE_ALARM = "mindtrackReconcile";
const MAX_CHECKPOINT_SEC = 90; // Tolerates MV3 alarm scheduling jitter while capping unexpected gaps
const VISIT_RETURN_COOLDOWN_MS = 5 * 60 * 1000;
const MAX_PENDING_DOMAINS = 25;
const MAX_PENDING_SEC_PER_DOMAIN = 3600;
const DEFAULT_IDLE_THRESHOLD_SEC = 120;

let blockedDomains = [];
let appliedIdleIntervalSec = null;
let reconcileQueue = Promise.resolve();

function normalizeIdleThresholdSeconds(value) {
  const num = Number(value);
  if (!Number.isFinite(num) || num <= 0) return DEFAULT_IDLE_THRESHOLD_SEC;
  return Math.max(15, Math.min(86400, Math.round(num)));
}

function applyIdleDetectionInterval(seconds) {
  const normalized = normalizeIdleThresholdSeconds(seconds);
  if (appliedIdleIntervalSec === normalized) return;
  appliedIdleIntervalSec = normalized;
  try {
    if (chrome.idle && chrome.idle.setDetectionInterval) {
      chrome.idle.setDetectionInterval(normalized);
    }
  } catch {
    // Ignore unsupported range errors cleanly.
  }
}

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
    return host.length <= 255 ? host : "";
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
      resolve({
        ok: false,
        reason: String(err),
        websiteTrackingEnabled: false,
        blockedDomains: [],
        limitReachedDomains: []
      });
    }
  });
}

async function resolveFocusedDomain(idleThresholdSeconds, keepActiveDuringMedia) {
  let activeTab = null;
  let windowFocused = false;
  try {
    const win = await chrome.windows.getLastFocused({ populate: true });
    windowFocused = Boolean(win && win.focused && win.state !== "minimized");
    if (win && Array.isArray(win.tabs)) {
      activeTab = win.tabs.find((t) => t.active) || null;
    }
  } catch {
    windowFocused = false;
  }

  const thresholdSec = normalizeIdleThresholdSeconds(idleThresholdSeconds);
  const idleState = await new Promise((resolve) => {
    chrome.idle.queryState(thresholdSec, (state) => resolve(state || "active"));
  });

  const keepMedia = keepActiveDuringMedia !== false;
  const mediaAllowed = keepMedia && Boolean(activeTab && activeTab.audible);
  if (!windowFocused || !activeTab || activeTab.incognito || idleState === "locked" || (idleState !== "active" && !mediaAllowed)) {
    return { domain: "", tabId: activeTab ? activeTab.id : null, resetTabVisitKey: false };
  }

  const domain = extractSafeDomain(activeTab.url);
  return {
    domain,
    tabId: activeTab.id || null,
    resetTabVisitKey: !domain
  };
}

function mergePendingHeartbeat(list, domain, addSec, addVisit, observedAtUtc) {
  const result = Array.isArray(list) ? list.slice() : [];
  if (!domain || (addSec <= 0 && addVisit <= 0)) return result;

  const observedDay = observedAtUtc ? observedAtUtc.slice(0, 10) : "";
  const existing = result.find((x) =>
    x.domain === domain &&
    ((x.observedAtUtc || "").slice(0, 10) === observedDay));
  if (existing) {
    existing.activeSeconds = Math.min(MAX_PENDING_SEC_PER_DOMAIN, (existing.activeSeconds || 0) + addSec);
    existing.visitDelta = Math.min(10, (existing.visitDelta || 0) + addVisit);
  } else {
    if (result.length >= MAX_PENDING_DOMAINS) {
      result.shift();
    }
    result.push({
      domain,
      activeSeconds: Math.min(MAX_PENDING_SEC_PER_DOMAIN, addSec),
      visitDelta: Math.min(10, addVisit),
      observedAtUtc: observedAtUtc || new Date().toISOString()
    });
  }
  return result;
}

async function drainPendingHeartbeats(queue, browser) {
  if (!Array.isArray(queue) || queue.length === 0) return { remaining: [], lastResp: null };

  const remaining = [];
  let lastResp = null;
  let broken = false;

  for (const item of queue) {
    if (broken) {
      remaining.push(item);
      continue;
    }

    const sendSec = Math.min(MAX_CHECKPOINT_SEC, Math.max(0, item.activeSeconds || 0));
    const sendVisits = Math.min(10, Math.max(0, item.visitDelta || 0));
    if (sendSec === 0 && sendVisits === 0) continue;

    const resp = await sendNative({
      type: "heartbeat",
      domain: item.domain,
      browser,
      activeSeconds: sendSec,
      visitDelta: sendVisits,
      observedAtUtc: item.observedAtUtc || new Date().toISOString()
    });
    lastResp = resp;

    if (!resp.ok) {
      remaining.push(item);
      broken = true;
    } else {
      const leftoverSec = (item.activeSeconds || 0) - sendSec;
      if (leftoverSec > 0) {
        remaining.push({
          domain: item.domain,
          activeSeconds: leftoverSec,
          visitDelta: 0,
          observedAtUtc: item.observedAtUtc || new Date().toISOString()
        });
      }
    }
  }

  return { remaining, lastResp };
}

function enqueueReconcile(reason) {
  reconcileQueue = reconcileQueue
    .then(() => reconcile(reason))
    .catch(() => {});
  return reconcileQueue;
}

async function reconcile(reason) {
  const now = Date.now();
  const browser = detectBrowserName();
  const stored = await chrome.storage.local.get([
    "activeSession",
    "lastTabDomainKey",
    "lastActiveSeenMs",
    "pendingHeartbeats",
    "idleThresholdSeconds",
    "keepActiveDuringMedia"
  ]);
  const prev = stored.activeSession || null;
  let pendingHeartbeats = Array.isArray(stored.pendingHeartbeats) ? stored.pendingHeartbeats : [];
  let idleThresholdSeconds = normalizeIdleThresholdSeconds(stored.idleThresholdSeconds);
  let keepActiveDuringMedia = typeof stored.keepActiveDuringMedia === "boolean" ? stored.keepActiveDuringMedia : true;
  applyIdleDetectionInterval(idleThresholdSeconds);

  const { domain: currentDomain, tabId, resetTabVisitKey } = await resolveFocusedDomain(idleThresholdSeconds, keepActiveDuringMedia);
  const currentTabDomainKey = currentDomain ? `${tabId || 0}:${currentDomain}` : "";

  // 1. Account for previous active session with sub-second remainder carryover.
  let latestResp = null;
  let sameDomainCarryMs = 0;
  let unackedPrevVisit = false;

  if (prev && prev.domain && typeof prev.startedAtMs === "number" && prev.startedAtMs > 0) {
    const prevObservedIso = new Date(prev.startedAtMs).toISOString();
    if (reason === "startup") {
      // Never attribute offline time across browser restart to active browsing.
      if (prev.visitPending) {
        pendingHeartbeats = mergePendingHeartbeat(pendingHeartbeats, prev.domain, 0, 1, prevObservedIso);
      }
    } else {
      const rawTotalMs = Math.max(0, now - prev.startedAtMs) + (prev.remainderMs || 0);
      const rawWholeSec = Math.floor(rawTotalMs / 1000);
      const cappedSec = Math.min(rawWholeSec, MAX_CHECKPOINT_SEC);
      const carryMs = currentDomain === prev.domain && rawWholeSec <= MAX_CHECKPOINT_SEC
        ? (rawTotalMs % 1000)
        : 0;

      if (cappedSec > 0 || prev.visitPending) {
        latestResp = await sendNative({
          type: "heartbeat",
          domain: prev.domain,
          browser,
          activeSeconds: cappedSec,
          visitDelta: prev.visitPending ? 1 : 0,
          observedAtUtc: prevObservedIso
        });

        if (latestResp.ok) {
          sameDomainCarryMs = carryMs;
        } else {
          // Preserve unacknowledged interval when MindTrack is restarting or temporarily unreachable.
          pendingHeartbeats = mergePendingHeartbeat(
            pendingHeartbeats,
            prev.domain,
            cappedSec,
            prev.visitPending ? 1 : 0,
            prevObservedIso);
          sameDomainCarryMs = carryMs;
        }
      } else if (currentDomain === prev.domain) {
        sameDomainCarryMs = carryMs;
        unackedPrevVisit = Boolean(prev.visitPending);
      }
    }
  }

  // 2. Query status if no heartbeat succeeded yet, then drain any buffered heartbeats on active connection.
  if (!latestResp) {
    latestResp = await sendNative({
      type: "status",
      domain: currentDomain,
      browser
    });
  }

  if (latestResp.ok && pendingHeartbeats.length > 0 && latestResp.websiteTrackingEnabled && !latestResp.isPaused) {
    const drained = await drainPendingHeartbeats(pendingHeartbeats, browser);
    pendingHeartbeats = drained.remaining;
    if (drained.lastResp) {
      latestResp = drained.lastResp;
    }
  }

  if (latestResp.ok) {
    if (typeof latestResp.idleThresholdSeconds === "number") {
      idleThresholdSeconds = normalizeIdleThresholdSeconds(latestResp.idleThresholdSeconds);
      applyIdleDetectionInterval(idleThresholdSeconds);
    }
    if (typeof latestResp.keepActiveDuringMedia === "boolean") {
      keepActiveDuringMedia = latestResp.keepActiveDuringMedia;
    }
  }

  blockedDomains = Array.isArray(latestResp.blockedDomains) ? latestResp.blockedDomains : [];

  // 3. Enforce Strict Focus website block if active tab matches blockedDomains.
  if (currentDomain && tabId && domainMatchesList(currentDomain, blockedDomains)) {
    const blockedUrl = chrome.runtime.getURL(`blocked.html?domain=${encodeURIComponent(currentDomain)}`);
    try {
      await chrome.tabs.update(tabId, { url: blockedUrl });
    } catch {
      // Tab closed before redirect.
    }
    await chrome.storage.local.set({
      activeSession: null,
      lastDomain: "",
      lastTabDomainKey: "",
      pendingHeartbeats,
      idleThresholdSeconds,
      keepActiveDuringMedia,
      connected: Boolean(latestResp.ok),
      websiteTrackingEnabled: Boolean(latestResp.websiteTrackingEnabled),
      isPaused: Boolean(latestResp.isPaused),
      lastUpdatedUtc: new Date(now).toISOString(),
      reason: latestResp.reason || ""
    });
    return;
  }

  // 4. Determine whether this focus event represents a new visit (vs brief Alt-Tab back to same unchanged tab).
  const prevTabKey = stored.lastTabDomainKey || "";
  const prevSeenMs = typeof stored.lastActiveSeenMs === "number" ? stored.lastActiveSeenMs : 0;
  let isNewVisit = false;
  if (currentDomain) {
    if (prev && prev.domain === currentDomain && prevTabKey === currentTabDomainKey) {
      isNewVisit = unackedPrevVisit;
    } else if (currentTabDomainKey !== prevTabKey || (now - prevSeenMs) > VISIT_RETURN_COOLDOWN_MS) {
      isNewVisit = true;
    }
  }

  const nextSession = currentDomain
    ? {
        domain: currentDomain,
        startedAtMs: now,
        remainderMs: sameDomainCarryMs,
        visitPending: isNewVisit
      }
    : null;

  await chrome.storage.local.set({
    activeSession: nextSession,
    lastDomain: currentDomain || "",
    lastTabDomainKey: currentDomain ? currentTabDomainKey : (resetTabVisitKey ? "" : prevTabKey),
    lastActiveSeenMs: currentDomain ? now : prevSeenMs,
    pendingHeartbeats,
    idleThresholdSeconds,
    keepActiveDuringMedia,
    connected: Boolean(latestResp.ok),
    websiteTrackingEnabled: Boolean(latestResp.websiteTrackingEnabled),
    isPaused: Boolean(latestResp.isPaused),
    lastUpdatedUtc: new Date(now).toISOString(),
    reason: latestResp.reason || ""
  });
}

function ensureAlarm() {
  chrome.alarms.create(RECONCILE_ALARM, { periodInMinutes: 1 });
}

chrome.runtime.onInstalled.addListener(() => {
  ensureAlarm();
  enqueueReconcile("installed");
});

chrome.runtime.onStartup.addListener(() => {
  ensureAlarm();
  enqueueReconcile("startup");
});

chrome.alarms.onAlarm.addListener((alarm) => {
  if (alarm.name === RECONCILE_ALARM) {
    enqueueReconcile("alarm");
  }
});

chrome.tabs.onActivated.addListener(() => {
  enqueueReconcile("tab_activated");
});

chrome.tabs.onUpdated.addListener((_tabId, changeInfo, tab) => {
  if (tab.active && (changeInfo.url || changeInfo.status === "complete" || changeInfo.audible !== undefined)) {
    enqueueReconcile("tab_updated");
  }
});

chrome.tabs.onRemoved.addListener(() => {
  enqueueReconcile("tab_removed");
});

chrome.windows.onFocusChanged.addListener(() => {
  enqueueReconcile("window_focus");
});

chrome.windows.onRemoved.addListener(() => {
  enqueueReconcile("window_removed");
});

if (chrome.windows && chrome.windows.onBoundsChanged) {
  chrome.windows.onBoundsChanged.addListener(() => {
    enqueueReconcile("window_bounds");
  });
}

chrome.idle.onStateChanged.addListener(() => {
  enqueueReconcile("idle_changed");
});

if (chrome.runtime && chrome.runtime.onSuspend) {
  chrome.runtime.onSuspend.addListener(() => {
    enqueueReconcile("suspend");
  });
}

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
