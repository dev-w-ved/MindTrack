async function render() {
  const data = await chrome.storage.local.get([
    "connected",
    "websiteTrackingEnabled",
    "isPaused",
    "lastDomain"
  ]);

  const badge = document.getElementById("statusBadge");
  const domainEl = document.getElementById("activeDomain");
  const btn = document.getElementById("toggleBtn");

  if (data.connected) {
    badge.textContent = data.isPaused ? "App Paused" : "Connected";
    badge.className = data.isPaused ? "badge" : "badge ok";
  } else {
    badge.textContent = "Disconnected";
    badge.className = "badge";
  }

  domainEl.textContent = data.lastDomain ? data.lastDomain : "No active tracked domain";

  const enabled = Boolean(data.websiteTrackingEnabled);
  btn.textContent = enabled ? "Pause Website Tracking" : "Enable Website Tracking";
  btn.className = enabled ? "paused" : "";
  btn.onclick = () => {
    chrome.runtime.sendMessage({ type: "set_enabled", enabled: !enabled }, () => {
      setTimeout(render, 150);
    });
  };
}

document.addEventListener("DOMContentLoaded", render);
