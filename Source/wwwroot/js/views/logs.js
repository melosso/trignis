let activeLevel = "ALL";
let autoRefreshTimer = null;
let autoRefreshActive = false;
let logOffset = 0;
let hasMoreLogs = false;
let currentLogs = [];

function setLevel(level) {
  activeLevel = level;
  const levels = ["ALL", "INF", "WRN", "ERR", "DBG"];
  levels.forEach((l) => {
    const btn = document.getElementById(`btn-${l}`);
    btn.className =
      "log-level-btn" +
      (l === level ? ` active active-${l === "ALL" ? "" : l}`.trimEnd() : "");
  });
  resetAndLoad();
}

function resetAndLoad() {
  logOffset = 0;
  currentLogs = [];
  load();
}

function loadMore() {
  load(true);
}

function toggleAutoRefresh() {
  autoRefreshActive = !autoRefreshActive;
  const btn = document.getElementById("autoRefreshBtn");
  btn.style.color = autoRefreshActive ? "hsl(var(--primary))" : "";
  btn.style.borderColor = autoRefreshActive ? "hsl(var(--primary) / 0.4)" : "";
  clearInterval(autoRefreshTimer);
  if (autoRefreshActive) autoRefreshTimer = setInterval(resetAndLoad, 10000);
}

async function load(append = false) {
  const limit = document.getElementById("limitSelect").value;
  const params = new URLSearchParams({ limit, offset: logOffset });
  if (activeLevel && activeLevel !== "ALL") params.set("level", activeLevel);

  try {
    const d = await fetch(`/ui/api/logs?${params}`).then((r) => r.json());
    document.getElementById("fileLabel").textContent = d.file ?? "";

    const newLogs = d.lines ?? [];
    currentLogs = append ? [...currentLogs, ...newLogs] : newLogs;
    hasMoreLogs = d.has_more ?? false;
    logOffset = currentLogs.length;

    document.getElementById("logCount").textContent = d.total
      ? `${currentLogs.length} of ${d.total} entries`
      : "";

    document.getElementById("loadMoreBtn").style.display = hasMoreLogs
      ? "inline-flex"
      : "none";

    const viewer = document.getElementById("logViewer");
    if (!currentLogs.length) {
      paint(
        viewer,
        html`<div class="log-line">
          <span class="log-msg muted">No log entries found</span>
        </div>`,
      );
      return;
    }

    // Render oldest→newest (top→bottom) so multi-line tree structures read naturally
    paint(
      viewer,
      html`${[...currentLogs].reverse().map((line) => {
        const lvl = (line.level ?? "INF").substring(0, 3).toUpperCase();
        return html`<div class="log-line">
          <span class="log-ts">${line.timestamp ?? ""}</span>
          <span class="log-lvl-${lvl}">[${lvl}]</span>
          <span class="log-msg">${line.message ?? ""}</span>
        </div>`;
      })}`,
    );
    // On first load (not "load more"), scroll to bottom so newest entries are visible
    if (!append) viewer.scrollTop = viewer.scrollHeight;
  } catch (e) {
    paint(
      document.getElementById("logViewer"),
      html`<div class="log-line">
        <span class="log-lvl-ERR">[ERR]</span>
        <span class="log-msg">Failed to load logs: ${e.message}</span>
      </div>`,
    );
  }
}

onReady(() => load());
