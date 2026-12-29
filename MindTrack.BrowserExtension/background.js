const NATIVE_HOST = "com.mindtrack.bridge";
const RECONCILE_ALARM = "mindtrackReconcile";
const MAX_CHECKPOINT_SEC = 90; // Tolerates MV3 alarm scheduling jitter while capping unexpected gaps
const VISIT_RETURN_COOLDOWN_MS = 5 * 60 * 1000;
const MAX_PENDING_DOMAINS = 100;
const MAX_PENDING_SEC_PER_DOMAIN = 3600;
const DEFAULT_IDLE_THRESHOLD_SEC = 120;
const NATIVE_CALL_TIMEOUT_MS = 6500;
const EVENT_DEBOUNCE_MS = 500;
const MAX_ALARM_GAP_SEC = 600; // Gaps above 10m across sleep/wake should not credit phantom active browsing

let blockedDomains = [];
let appliedIdleIntervalSec = null;
let reconcileQueue = Promise.resolve();
let reconcileDebounceTimer = null;
let nativePort = null;
const nativeWaiters = [];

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

function buildRequestId() {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
    return crypto.randomUUID();
  }
  return `mt-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
}

function getLocalDateHourKey(observedAtUtc) {
  const dt = observedAtUtc ? new Date(observedAtUtc) : new Date();
  if (Number.isNaN(dt.getTime())) {
    const fallback = new Date();
    return `${fallback.getFullYear()}-${fallback.getMonth() + 1}-${fallback.getDate()}-${fallback.getHours()}`;
  }
  return `${dt.getFullYear()}-${dt.getMonth() + 1}-${dt.getDate()}-${dt.getHours()}`;
}

function extractSafeDomain(rawUrl) {
  if (!rawUrl || typeof rawUrl !== "string") return "";
  try {
    const parsed = new URL(rawUrl);
    if (parsed.protocol !== "http:" && parsed.protocol !== "https:") {
      return "";
    }
    let host = (parsed.hostname || "").toLowerCase().replace(/\.+$/, "");
    if (host.startsWith("www.")) host = host.slice(4);
    // Reject single-label hostnames (e.g., localhost) to match desktop domain rules and prevent queue poisoning.
    if (!host || !host.includes(".") || host.length > 255) return "";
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

function makeNativeErrorResponse(reason) {
  return {
    ok: false,
    reason: reason || "no_response",
    websiteTrackingEnabled: false,
    blockedDomains: [],
    limitReachedDomains: []
  };
}

function resetNativePort(reason) {
  if (nativePort) {
    try { nativePort.disconnect(); } catch { /* ignore */ }
    nativePort = null;
  }
  while (nativeWaiters.length > 0) {
    const waiter = nativeWaiters.shift();
    clearTimeout(waiter.timerId);
    waiter.resolve(makeNativeErrorResponse(reason || "port_disconnected"));
  }
}

function ensureNativePort() {
  if (nativePort) return nativePort;
  if (!chrome.runtime || !chrome.runtime.connectNative) return null;

  const port = chrome.runtime.connectNative(NATIVE_HOST);
  port.onMessage.addListener((response) => {
    const waiter = nativeWaiters.shift();
    if (!waiter) return;
    clearTimeout(waiter.timerId);
    waiter.resolve(response || makeNativeErrorResponse("empty_response"));
  });

  port.onDisconnect.addListener(() => {
    const msg = chrome.runtime.lastError ? chrome.runtime.lastError.message : "port_disconnected";
    if (nativePort === port) {
      nativePort = null;
    }
    resetNativePort(msg);
  });

  nativePort = port;
  return port;
}

async function sendNative(payload) {
  const port = (() => {
    try { return ensureNativePort(); } catch { return null; }
  })();

  if (port) {
    return new Promise((resolve) => {
      const entry = {
        resolve,
        timerId: setTimeout(() => {
          const idx = nativeWaiters.indexOf(entry);
          if (idx >= 0) nativeWaiters.splice(idx, 1);
          resetNativePort("native_timeout");
          resolve(makeNativeErrorResponse("native_timeout"));
        }, NATIVE_CALL_TIMEOUT_MS)
      };

      nativeWaiters.push(entry);
      try {
        port.postMessage(payload);
      } catch (err) {
        const idx = nativeWaiters.indexOf(entry);
        if (idx >= 0) nativeWaiters.splice(idx, 1);
        clearTimeout(entry.timerId);
        resetNativePort(String(err));
        resolve(makeNativeErrorResponse(String(err)));
      }
    });
  }

  return new Promise((resolve) => {
    try {
      chrome.runtime.sendNativeMessage(NATIVE_HOST, payload, (response) => {
        if (chrome.runtime.lastError || !response) {
          resolve(makeNativeErrorResponse(chrome.runtime.lastError ? chrome.runtime.lastError.message : "no_response"));
          return;
        }
        resolve(response);
      });
    } catch (err) {
      resolve(makeNativeErrorResponse(String(err)));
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

function mergePendingHeartbeat(list, domain, addSec, addVisit, observedAtUtc, historyGeneration, overflowState) {
  const result = Array.isArray(list) ? list.slice() : [];
  const overflow = overflowState && typeof overflowState === "object"
    ? {
        active: Boolean(overflowState.active),
        droppedCount: Number(overflowState.droppedCount) || 0,
        droppedSeconds: Number(overflowState.droppedSeconds) || 0,
        lastDomain: overflowState.lastDomain || "",
        lastUtc: overflowState.lastUtc || ""
      }
    : { active: false, droppedCount: 0, droppedSeconds: 0, lastDomain: "", lastUtc: "" };

  if (!domain || (addSec <= 0 && addVisit <= 0)) {
    return { queue: result, overflow };
  }

  const observedKey = getLocalDateHourKey(observedAtUtc);
  const gen = typeof historyGeneration === "number" ? historyGeneration : 0;
  const existing = result.find((x) =>
    x.domain === domain &&
    (getLocalDateHourKey(x.observedAtUtc) === observedKey) &&
    ((typeof x.historyGeneration === "number" ? x.historyGeneration : 0) === gen));
  if (existing) {
    const nextSec = (existing.activeSeconds || 0) + addSec;
    if (nextSec > MAX_PENDING_SEC_PER_DOMAIN) {
      overflow.active = true;
      overflow.droppedCount += 1;
      overflow.droppedSeconds += (nextSec - MAX_PENDING_SEC_PER_DOMAIN);
      overflow.lastDomain = domain;
      overflow.lastUtc = observedAtUtc || new Date().toISOString();
    }
    existing.activeSeconds = Math.min(MAX_PENDING_SEC_PER_DOMAIN, nextSec);
    existing.visitDelta = Math.min(10, (existing.visitDelta || 0) + addVisit);
    if (!existing.requestId) {
      existing.requestId = buildRequestId();
    }
  } else if (result.length >= MAX_PENDING_DOMAINS) {
    // Explicit backpressure: preserve previously queued domains untouched instead of silently evicting history.
    overflow.active = true;
    overflow.droppedCount += 1;
    overflow.droppedSeconds += Math.max(0, addSec);
    overflow.lastDomain = domain;
    overflow.lastUtc = observedAtUtc || new Date().toISOString();
  } else {
    result.push({
      domain,
      activeSeconds: Math.min(MAX_PENDING_SEC_PER_DOMAIN, addSec),
      visitDelta: Math.min(10, addVisit),
      observedAtUtc: observedAtUtc || new Date().toISOString(),
      historyGeneration: gen,
      requestId: buildRequestId()
    });
  }
  return { queue: result, overflow };
}

function updateOverflowBadge(overflow) {
  try {
    if (!chrome.action || !chrome.action.setBadgeText) return;
    if (overflow && overflow.active) {
      chrome.action.setBadgeText({ text: "!" });
      if (chrome.action.setBadgeBackgroundColor) {
        chrome.action.setBadgeBackgroundColor({ color: "#F59E0B" });
      }
    } else {
      chrome.action.setBadgeText({ text: "" });
    }
  } catch {
    // Ignore badge errors cleanly.
  }
}

async function drainPendingHeartbeats(queue, browser, activeGeneration) {
  if (!Array.isArray(queue) || queue.length === 0) return { remaining: [], lastResp: null };

  const remaining = [];
  let lastResp = null;
  let broken = false;

  for (const item of queue) {
    const itemGen = typeof item.historyGeneration === "number" ? item.historyGeneration : 0;
    if (typeof activeGeneration === "number" && itemGen < activeGeneration) {
      continue;
    }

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
      observedAtUtc: item.observedAtUtc || new Date().toISOString(),
      historyGeneration: itemGen,
      requestId: item.requestId || buildRequestId()
    });
    lastResp = resp;

    if (resp.ok && typeof resp.websiteHistoryGeneration === "number" && itemGen < resp.websiteHistoryGeneration) {
      activeGeneration = resp.websiteHistoryGeneration;
      continue;
    }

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
          observedAtUtc: item.observedAtUtc || new Date().toISOString(),
          historyGeneration: itemGen,
          requestId: buildRequestId()
        });
      }
    }
  }

  return { remaining, lastResp };
}

function enqueueReconcile(reason) {
  if (reconcileDebounceTimer !== null) {
    clearTimeout(reconcileDebounceTimer);
    reconcileDebounceTimer = null;
  }
  reconcileQueue = reconcileQueue
    .then(() => reconcile(reason))
    .catch(() => {});
  return reconcileQueue;
}

function scheduleDebouncedReconcile(reason, delayMs = EVENT_DEBOUNCE_MS) {
  if (reconcileDebounceTimer !== null) {
    clearTimeout(reconcileDebounceTimer);
  }
  reconcileDebounceTimer = setTimeout(() => {
    reconcileDebounceTimer = null;
    enqueueReconcile(reason);
  }, delayMs);
}

async function reconcile(reason) {
  const now = Date.now();
  const browser = detectBrowserName();
  const stored = await chrome.storage.local.get([
    "activeSession",
    "lastTabDomainKey",
    "lastActiveSeenMs",
    "pendingHeartbeats",
    "queueOverflow",
    "idleThresholdSeconds",
    "keepActiveDuringMedia",
    "websiteTrackingEnabled",
    "websiteHistoryGeneration",
    "blockedDomains"
  ]);
  if (Array.isArray(stored.blockedDomains)) {
    blockedDomains = stored.blockedDomains;
  }
  let prev = stored.activeSession || null;
  let pendingHeartbeats = Array.isArray(stored.pendingHeartbeats) ? stored.pendingHeartbeats : [];
  let queueOverflow = stored.queueOverflow && typeof stored.queueOverflow === "object"
    ? {
        active: Boolean(stored.queueOverflow.active),
        droppedCount: Number(stored.queueOverflow.droppedCount) || 0,
        droppedSeconds: Number(stored.queueOverflow.droppedSeconds) || 0,
        lastDomain: stored.queueOverflow.lastDomain || "",
        lastUtc: stored.queueOverflow.lastUtc || ""
      }
    : { active: false, droppedCount: 0, droppedSeconds: 0, lastDomain: "", lastUtc: "" };
  let idleThresholdSeconds = normalizeIdleThresholdSeconds(stored.idleThresholdSeconds);
  let keepActiveDuringMedia = typeof stored.keepActiveDuringMedia === "boolean" ? stored.keepActiveDuringMedia : true;
  let websiteTrackingKnownOn = stored.websiteTrackingEnabled === true;
  let websiteHistoryGeneration = typeof stored.websiteHistoryGeneration === "number" ? stored.websiteHistoryGeneration : 0;
  applyIdleDetectionInterval(idleThresholdSeconds);

  const { domain: currentDomain, tabId, resetTabVisitKey } = await resolveFocusedDomain(idleThresholdSeconds, keepActiveDuringMedia);
  const currentTabDomainKey = currentDomain ? `${tabId || 0}:${currentDomain}` : "";

  // Query status first (without sending any domain) so tracking enablement and clear-history generation are verified before flushing queued items.
  let latestResp = await sendNative({
    type: "status",
    browser
  });

  if (latestResp.ok) {
    if (typeof latestResp.idleThresholdSeconds === "number") {
      idleThresholdSeconds = normalizeIdleThresholdSeconds(latestResp.idleThresholdSeconds);
      applyIdleDetectionInterval(idleThresholdSeconds);
    }
    if (typeof latestResp.keepActiveDuringMedia === "boolean") {
      keepActiveDuringMedia = latestResp.keepActiveDuringMedia;
    }

    const remoteGen = typeof latestResp.websiteHistoryGeneration === "number"
      ? latestResp.websiteHistoryGeneration
      : websiteHistoryGeneration;
    if (remoteGen > websiteHistoryGeneration || latestResp.websiteTrackingEnabled === false) {
      pendingHeartbeats = [];
      queueOverflow = { active: false, droppedCount: 0, droppedSeconds: 0, lastDomain: "", lastUtc: "" };
      prev = null;
    }
    websiteHistoryGeneration = remoteGen;
    websiteTrackingKnownOn = Boolean(latestResp.websiteTrackingEnabled);
  }

  // 1. Account for previous active session only when website tracking has been confirmed enabled.
  let sameDomainCarryMs = 0;
  let unackedPrevVisit = false;

  if (websiteTrackingKnownOn && prev && prev.domain && typeof prev.startedAtMs === "number" && prev.startedAtMs > 0) {
    const prevGen = typeof prev.historyGeneration === "number" ? prev.historyGeneration : 0;
    if (prevGen >= websiteHistoryGeneration) {
      const prevObservedIso = new Date(prev.startedAtMs).toISOString();
      if (reason === "startup") {
        // Never attribute offline time across browser restart to active browsing.
        if (prev.visitPending) {
          const merged = mergePendingHeartbeat(pendingHeartbeats, prev.domain, 0, 1, prevObservedIso, prevGen, queueOverflow);
          pendingHeartbeats = merged.queue;
          queueOverflow = merged.overflow;
        }
      } else {
        const rawTotalMs = Math.max(0, now - prev.startedAtMs) + (prev.remainderMs || 0);
        const rawWholeSec = Math.floor(rawTotalMs / 1000);
        const isLargeSleepGap = rawWholeSec > MAX_ALARM_GAP_SEC;
        const cappedSec = isLargeSleepGap ? 0 : Math.min(rawWholeSec, MAX_CHECKPOINT_SEC);
        const carryMs = !isLargeSleepGap && currentDomain === prev.domain && rawWholeSec <= MAX_CHECKPOINT_SEC
          ? (rawTotalMs % 1000)
          : 0;

        if (cappedSec > 0 || prev.visitPending) {
          const reqId = buildRequestId();
          latestResp = await sendNative({
            type: "heartbeat",
            domain: prev.domain,
            browser,
            activeSeconds: cappedSec,
            visitDelta: prev.visitPending ? 1 : 0,
            observedAtUtc: prevObservedIso,
            historyGeneration: prevGen,
            requestId: reqId
          });

          if (latestResp.ok) {
            if (typeof latestResp.websiteHistoryGeneration === "number" && latestResp.websiteHistoryGeneration > websiteHistoryGeneration) {
              websiteHistoryGeneration = latestResp.websiteHistoryGeneration;
              pendingHeartbeats = [];
              queueOverflow = { active: false, droppedCount: 0, droppedSeconds: 0, lastDomain: "", lastUtc: "" };
            } else {
              sameDomainCarryMs = carryMs;
            }
          } else {
            // Preserve unacknowledged interval when TYME is restarting or temporarily unreachable.
            const merged = mergePendingHeartbeat(
              pendingHeartbeats,
              prev.domain,
              cappedSec,
              prev.visitPending ? 1 : 0,
              prevObservedIso,
              prevGen,
              queueOverflow);
            pendingHeartbeats = merged.queue;
            queueOverflow = merged.overflow;
            sameDomainCarryMs = carryMs;
          }
        } else if (currentDomain === prev.domain) {
          sameDomainCarryMs = carryMs;
          unackedPrevVisit = Boolean(prev.visitPending);
        }
      }
    }
  }

  // 2. Drain any buffered heartbeats from the current generation when connected and tracking is active.
  if (latestResp.ok && pendingHeartbeats.length > 0 && latestResp.websiteTrackingEnabled && !latestResp.isPaused) {
    const drained = await drainPendingHeartbeats(pendingHeartbeats, browser, websiteHistoryGeneration);
    pendingHeartbeats = drained.remaining;
    if (pendingHeartbeats.length === 0 && queueOverflow.active) {
      queueOverflow.active = false;
    }
    if (drained.lastResp) {
      latestResp = drained.lastResp;
    }
  }

  if (latestResp.ok && (latestResp.websiteTrackingEnabled === false ||
      (typeof latestResp.websiteHistoryGeneration === "number" && latestResp.websiteHistoryGeneration > websiteHistoryGeneration))) {
    if (typeof latestResp.websiteHistoryGeneration === "number") {
      websiteHistoryGeneration = latestResp.websiteHistoryGeneration;
    }
    pendingHeartbeats = [];
    queueOverflow = { active: false, droppedCount: 0, droppedSeconds: 0, lastDomain: "", lastUtc: "" };
  }

  updateOverflowBadge(queueOverflow);

  if (latestResp.ok && Array.isArray(latestResp.blockedDomains)) {
    blockedDomains = latestResp.blockedDomains;
  }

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
      queueOverflow,
      blockedDomains,
      idleThresholdSeconds,
      keepActiveDuringMedia,
      websiteHistoryGeneration,
      connected: Boolean(latestResp.ok),
      websiteTrackingEnabled: Boolean(latestResp.websiteTrackingEnabled),
      isPaused: Boolean(latestResp.isPaused),
      lastUpdatedUtc: new Date(now).toISOString(),
      reason: latestResp.reason || ""
    });
    return;
  }

  if (!websiteTrackingKnownOn) {
    await chrome.storage.local.set({
      activeSession: null,
      lastDomain: "",
      lastTabDomainKey: "",
      lastActiveSeenMs: 0,
      pendingHeartbeats: [],
      queueOverflow: { active: false, droppedCount: 0, droppedSeconds: 0, lastDomain: "", lastUtc: "" },
      blockedDomains,
      idleThresholdSeconds,
      keepActiveDuringMedia,
      websiteHistoryGeneration,
      connected: Boolean(latestResp.ok),
      websiteTrackingEnabled: false,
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
        visitPending: isNewVisit,
        historyGeneration: websiteHistoryGeneration
      }
    : null;

  await chrome.storage.local.set({
    activeSession: nextSession,
    lastDomain: currentDomain || "",
    lastTabDomainKey: currentDomain ? currentTabDomainKey : (resetTabVisitKey ? "" : prevTabKey),
    lastActiveSeenMs: currentDomain ? now : prevSeenMs,
    pendingHeartbeats,
    queueOverflow,
    blockedDomains,
    idleThresholdSeconds,
    keepActiveDuringMedia,
    websiteHistoryGeneration,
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
  scheduleDebouncedReconcile("tab_activated");
});

chrome.tabs.onUpdated.addListener((_tabId, changeInfo, tab) => {
  if (tab.active && (changeInfo.url || changeInfo.status === "complete" || changeInfo.audible !== undefined)) {
    scheduleDebouncedReconcile("tab_updated");
  }
});

chrome.tabs.onRemoved.addListener(() => {
  scheduleDebouncedReconcile("tab_removed");
});

chrome.windows.onFocusChanged.addListener(() => {
  scheduleDebouncedReconcile("window_focus");
});

chrome.windows.onRemoved.addListener(() => {
  scheduleDebouncedReconcile("window_removed");
});

if (chrome.windows && chrome.windows.onBoundsChanged) {
  chrome.windows.onBoundsChanged.addListener(() => {
    scheduleDebouncedReconcile("window_bounds");
  });
}

chrome.idle.onStateChanged.addListener(() => {
  enqueueReconcile("idle_changed");
});

if (chrome.runtime && chrome.runtime.onSuspend) {
  chrome.runtime.onSuspend.addListener(() => {
    enqueueReconcile("suspend").finally(() => resetNativePort("suspend"));
  });
}

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg && msg.type === "set_enabled") {
    reconcileQueue = reconcileQueue
      .then(async () => {
        const resp = await sendNative({
          type: "set_enabled",
          enabled: Boolean(msg.enabled),
          browser: detectBrowserName()
        });
        const update = {
          connected: Boolean(resp.ok),
          websiteTrackingEnabled: Boolean(resp.websiteTrackingEnabled)
        };
        if (typeof resp.websiteHistoryGeneration === "number") {
          update.websiteHistoryGeneration = resp.websiteHistoryGeneration;
        }
        if (Array.isArray(resp.blockedDomains)) {
          blockedDomains = resp.blockedDomains;
          update.blockedDomains = resp.blockedDomains;
        }
        if (!resp.websiteTrackingEnabled) {
          update.activeSession = null;
          update.pendingHeartbeats = [];
          update.lastDomain = "";
        }
        await chrome.storage.local.set(update);
        sendResponse(resp);
      })
      .catch((err) => {
        sendResponse(makeNativeErrorResponse(err && err.message ? err.message : "set_enabled_failed"));
      });
    return true;
  }
  return false;
});
