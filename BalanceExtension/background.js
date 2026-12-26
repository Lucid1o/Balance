// Balance Service Worker — bridges Chrome/Edge tabs to the local Balance app (127.0.0.1:47291).

const BRIDGE_URL = "http://127.0.0.1:47291/api/tabs";
const POLL_MS = 350;

let lastConnected = false;
let lastKnownTabs = [];
let lastMultipliers = {};

function detectBrowserName() {
  const ua = (navigator.userAgent || "").toLowerCase();
  if (ua.includes("edg/")) return "msedge";
  if (ua.includes("brave")) return "brave";
  if (ua.includes("opr/")) return "opera";
  if (ua.includes("vivaldi")) return "vivaldi";
  return "chrome";
}

function sendTabMessage(tabId, message) {
  return new Promise((resolve) => {
    try {
      chrome.tabs.sendMessage(tabId, message, (resp) => {
        if (chrome.runtime.lastError || !resp) {
          resolve(null);
        } else {
          resolve(resp);
        }
      });
    } catch {
      resolve(null);
    }
  });
}

function isRestrictedUrl(url) {
  if (!url) return true;
  return (
    url.startsWith("chrome://") ||
    url.startsWith("edge://") ||
    url.startsWith("about:") ||
    url.startsWith("chrome-extension://") ||
    url.startsWith("https://chrome.google.com/webstore") ||
    url.startsWith("https://chromewebstore.google.com") ||
    url.startsWith("https://microsoftedge.microsoft.com/addons")
  );
}

async function restoreAllTabs() {
  const prevIds = Object.keys(lastMultipliers);
  lastMultipliers = {};
  for (const idStr of prevIds) {
    const id = Number(idStr);
    if (!Number.isNaN(id)) {
      await sendTabMessage(id, { type: "balance_set_volume", multiplier: 1.0 });
    }
  }
}

let polling = false;
async function syncWithBalance() {
  if (polling) return;
  polling = true;

  try {
    const windows = await chrome.windows.getAll({ populate: false });
    const focusedWinIds = new Set(windows.filter(w => w.focused).map(w => w.id));
    const tabs = await chrome.tabs.query({});
    const payloadTabs = [];

    for (const tab of tabs) {
      if (tab.id == null) continue;
      // Only probe audible tabs (plus active tabs to catch playing state early).
      if (!tab.audible && !lastMultipliers[String(tab.id)]) continue;

      const restricted = isRestrictedUrl(tab.url);
      let status = null;
      if (!restricted) {
        status = await sendTabMessage(tab.id, { type: "balance_probe" });
      }

      const controllable = !restricted && status !== null && status.controllable !== false;
      let reason = null;
      if (restricted) {
        reason = "Browser system page — can't control";
      } else if (status === null) {
        reason = "Reload this tab to let Balance control it";
      } else if (status.controllable === false) {
        reason = "Can't control audio in this tab";
      }

      payloadTabs.push({
        tabId: tab.id,
        windowId: tab.windowId ?? -1,
        title: tab.title || "Browser Tab",
        url: tab.url || "",
        favIconUrl: tab.favIconUrl || null,
        audible: Boolean(tab.audible),
        active: Boolean(tab.active),
        windowFocused: focusedWinIds.has(tab.windowId),
        hasVideo: Boolean(status && status.hasVideo),
        mediaPlaying: Boolean(status && status.mediaPlaying),
        pageKindHint: status ? String(status.pageKindHint || "") : "",
        pageGenre: status ? String(status.pageGenre || "") : "",
        hasCaptionsSpeech: Boolean(status && status.hasCaptionsSpeech),
        micActive: Boolean(status && status.micActive),
        controllable,
        uncontrollableReason: reason,
        level: status ? Number(status.level || 0) : (tab.audible ? 0.25 : 0)
      });
    }

    lastKnownTabs = payloadTabs;

    const res = await fetch(BRIDGE_URL, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        browser: detectBrowserName(),
        tabs: payloadTabs
      })
    });

    if (!res.ok) {
      throw new Error("Bridge HTTP " + res.status);
    }

    const data = await res.json();
    lastConnected = true;

    const volumes = (data && data.volumes) || {};
    lastMultipliers = volumes;

    for (const tab of payloadTabs) {
      if (!tab.controllable) continue;
      const mult = volumes[String(tab.tabId)];
      const value = typeof mult === "number" ? mult : 1.0;
      await sendTabMessage(tab.tabId, { type: "balance_set_volume", multiplier: value });
    }
  } catch {
    if (lastConnected) {
      lastConnected = false;
      await restoreAllTabs();
    }
  } finally {
    polling = false;
  }
}

setInterval(syncWithBalance, POLL_MS);
chrome.windows.onFocusChanged.addListener(() => syncWithBalance());
chrome.tabs.onActivated.addListener(() => syncWithBalance());
chrome.tabs.onUpdated.addListener((_id, changeInfo) => {
  if (changeInfo.audible !== undefined || changeInfo.title !== undefined) {
    syncWithBalance();
  }
});

chrome.runtime.onMessage.addListener((msg, _sender, sendResponse) => {
  if (msg && msg.type === "popup_status") {
    sendResponse({
      connected: lastConnected,
      tabs: lastKnownTabs.map(t => ({
        title: t.title,
        volumePct: Math.round((lastMultipliers[String(t.tabId)] ?? 1.0) * 100),
        controllable: t.controllable,
        windowFocused: t.windowFocused && t.active
      }))
    });
  }
});

syncWithBalance();
