async function load() {
  await Promise.all([
    loadOverview(),
    loadHealth(),
    loadConnections(),
    loadSyncState(),
  ]);
}

async function loadOverview() {
  try {
    const d = await fetch("/ui/api/overview").then((r) => r.json());
    document.getElementById("statEnvs").textContent =
      d.environment_count ?? "-";
    document.getElementById("statObjects").textContent =
      d.tracking_object_count ?? "-";
    document.getElementById("statEndpoints").textContent =
      d.endpoint_count ?? "-";
    document.getElementById("statDl").textContent =
      d.dead_letters?.total ?? "-";
    if (d.dead_letters) {
      document.getElementById("statDlSub").textContent =
        `${d.dead_letters.last_24h ?? 0} last 24h · ${d.dead_letters.last_hour ?? 0} last hour`;
    }
    const v = (d.version ?? "").split("+")[0];
    document.getElementById("versionLabel").textContent = v ? `v${v}` : "";
    document.getElementById("sidebarVersion").textContent = v ? `v${v}` : "";
  } catch (e) {
    console.error("overview", e);
  }
}

async function loadHealth() {
  try {
    const d = await fetch("/health").then((r) => r.json());
    document.getElementById("healthStatus").textContent = d.status ?? "-";
    document.getElementById("healthUptime").textContent = d.uptime ?? "-";
    document.getElementById("healthVersion").textContent =
      (d.version ?? "").split("+")[0] || "-";
    document.getElementById("healthDb").textContent =
      d.checks?.database?.status ?? "-";
    const ok = d.status === "healthy";
    const badge = document.getElementById("healthBadge");
    badge.textContent = d.status ?? "unknown";
    badge.className = `badge ${ok ? "badge-success" : "badge-warning"}`;
  } catch (e) {
    document.getElementById("healthBadge").textContent = "unavailable";
    document.getElementById("healthBadge").className = "badge badge-muted";
  }
}

async function loadConnections() {
  const el = document.getElementById("connHealthBody");
  try {
    const d = await fetch("/health/connections").then((r) => r.json());
    const entries = Object.entries(d);
    if (!entries.length) {
      paint(
        el,
        html`<span class="muted" style="font-size:0.8rem"
          >No connections monitored</span
        >`,
      );
      return;
    }
    paint(
      el,
      html`<div class="kv-grid">
        ${entries.map(([k, v]) => {
          const ok = v?.is_healthy;
          return html`<span class="kv-key">${k}</span>
            <span class="kv-val flex items-center gap-2"
              ><span class="status-dot ${ok ? "ok" : "err"}"></span>
              ${ok ? "Healthy" : v?.last_error}</span
            >`;
        })}
      </div>`,
    );
  } catch (e) {
    paint(
      el,
      html`<span class="muted" style="font-size:0.8rem"
        >Health endpoint unavailable</span
      >`,
    );
  }
}

function reltime(iso) {
  if (!iso) return "-";
  const s = (Date.now() - new Date(iso)) / 1000;
  if (s < 60) return "just now";
  if (s < 3600) return `${Math.floor(s / 60)}m ago`;
  if (s < 86400) return `${Math.floor(s / 3600)}h ago`;
  return `${Math.floor(s / 86400)}d ago`;
}

async function loadSyncState() {
  const body = document.getElementById("syncBody");
  try {
    const d = await fetch("/health/state").then((r) => r.json());
    const envs = d.environments ?? [];
    const totalObjs = envs.reduce((n, e) => n + (e.objects?.length ?? 0), 0);
    document.getElementById("syncCount").textContent =
      `${envs.length} environment${envs.length !== 1 ? "s" : ""} · ${totalObjs} object${totalObjs !== 1 ? "s" : ""}`;

    const rows = envs.flatMap((env) => {
      const objs = env.objects ?? [];
      const header = html`<tr class="sync-env-row">
        <td colspan="4">
          <span class="badge badge-muted">${env.name}</span>
          <span class="muted" style="font-size:0.75rem;margin-left:0.5rem"
            >${objs.length} object${objs.length !== 1 ? "s" : ""}</span
          >
        </td>
      </tr>`;
      const objRows = objs.map(
        (obj) =>
          html`<tr>
            <td>${obj.object_name}</td>
            <td class="muted">${obj.last_version ?? "-"}</td>
            <td class="muted" title=${obj.last_updated ?? ""}>
              ${reltime(obj.last_updated)}
            </td>
            <td style="text-align:right">
              <button
                class="btn btn-ghost"
                style="height:1.75rem;font-size:0.75rem"
                @click=${() => resetSync(env.name, obj.object_name)}
                title="Clear the stored version so the next cycle re-initialises this object"
              >
                Reset
              </button>
            </td>
          </tr>`,
      );
      return [header, ...objRows];
    });

    paint(
      body,
      rows.length
        ? html`${rows}`
        : html`<tr>
            <td colspan="4" class="empty-state">No objects tracked yet</td>
          </tr>`,
    );
  } catch (e) {
    paint(
      body,
      html`<tr>
        <td colspan="4" class="empty-state muted">Sync state unavailable</td>
      </tr>`,
    );
  }
}

async function resetSync(envName, objectName) {
  const confirmed = confirm(
    `Reset sync state for "${objectName}" in ${envName}?\n\n` +
      `The stored version is cleared. On the next cycle the object re-initialises using its ` +
      `InitialSyncMode. "Full" replays every row, which can be a large export.`,
  );
  if (!confirmed) return;

  try {
    const r = await postJson(
      `/ui/api/state/${encodeURIComponent(envName)}/${encodeURIComponent(objectName)}/reset`,
    );
    if (!r.ok) {
      const body = await r.json().catch(() => null);
      alert(body?.error ?? "Reset failed.");
      return;
    }
    await loadSyncState();
  } catch (e) {
    alert("Reset failed — is the server running?");
  }
}

onReady(load);
