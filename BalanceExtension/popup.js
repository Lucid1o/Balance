chrome.runtime.sendMessage({ type: "popup_status" }, (resp) => {
  const statusEl = document.getElementById("status");
  const tabsEl = document.getElementById("tabs");

  if (!resp || !resp.connected) {
    statusEl.textContent = "App closed";
    statusEl.className = "pill off";
    tabsEl.innerHTML = '<div class="empty">Open Balance.exe to control tabs separately.</div>';
    return;
  }

  statusEl.textContent = "Connected";
  statusEl.className = "pill";

  if (!resp.tabs || resp.tabs.length === 0) {
    tabsEl.innerHTML = '<div class="empty">No tabs playing audio right now.</div>';
    return;
  }

  tabsEl.innerHTML = resp.tabs.map(t => `
    <div class="tab">
      <div class="tab-row">
        <div class="tab-title">${escapeHtml(t.title)}</div>
        <div class="pct">${t.volumePct}%</div>
      </div>
      ${t.controllable ? "" : '<div class="warn">Can\'t control this tab (reload page)</div>'}
    </div>
  `).join("");
});

function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, c => ({
    "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;"
  }[c]));
}
