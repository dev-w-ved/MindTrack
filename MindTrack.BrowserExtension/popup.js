async function render() {
  const data = await chrome.storage.local.get([
    "connected",
    "websiteTrackingEnabled",
    "isPaused",
    "lastDomain",
    "queueOverflow"
  ]);

  const badge = document.getElementById("statusBadge");
  const domainEl = document.getElementById("activeDomain");
  const overflowEl = document.getElementById("overflowBanner");
  const btn = document.getElementById("toggleBtn");

  if (data.connected) {
    badge.textContent = data.isPaused ? "App Paused" : "Connected";
    badge.className = data.isPaused ? "badge" : "badge ok";
  } else {
    badge.textContent = "Disconnected";
    badge.className = "badge";
  }

  const ov = data.queueOverflow;
  if (overflowEl) {
    if (ov && ov.active) {
      overflowEl.textContent = `Offline queue full (${ov.droppedSeconds || 0}s refused to protect older history). Open TYME to sync.`;
      overflowEl.style.display = "block";
    } else if (ov && ov.droppedCount > 0) {
      overflowEl.textContent = `Prior offline queue hit cap (${ov.droppedSeconds || 0}s skipped while disconnected).`;
      overflowEl.style.display = "block";
    } else {
      overflowEl.style.display = "none";
    }
  }

  domainEl.textContent = data.lastDomain ? data.lastDomain : "No active tracked domain";

  const enabled = Boolean(data.websiteTrackingEnabled);
  btn.textContent = enabled ? "Pause Website Tracking" : "Enable Website Tracking";
  btn.className = enabled ? "paused" : "";
  btn.disabled = false;
  btn.onclick = () => {
    btn.disabled = true;
    chrome.runtime.sendMessage({ type: "set_enabled", enabled: !enabled }, (resp) => {
      if (chrome.runtime.lastError || !resp || !resp.ok) {
        badge.textContent = chrome.runtime.lastError ? "Disconnected" : (resp && resp.isPaused ? "App Paused" : "Disconnected");
        badge.className = "badge";
      }
      render();
    });
  };
}

document.addEventListener("DOMContentLoaded", render);
