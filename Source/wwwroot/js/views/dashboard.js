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
    const d = await getJson("/ui/api/overview");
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
    showOverview(d);
  } catch (e) {
    console.error("overview", e);
  }
}

async function loadHealth() {
  try {
    const d = await getJson("/health");
    document.getElementById("healthUptime").textContent = d.uptime ?? "-";
    document.getElementById("healthVersion").textContent =
      (d.version ?? "").split("+")[0] || "-";
    document.getElementById("healthDb").textContent =
      d.checks?.database?.status ?? "-";
    const ok = d.status === "healthy";
    const badge = document.getElementById("healthBadge");
    badge.textContent = d.status ?? "unknown";
    badge.className = `subtitle status ${ok ? "ok" : "warn"}`;
  } catch (e) {
    document.getElementById("healthBadge").textContent = "unavailable";
    document.getElementById("healthBadge").className = "subtitle status";
  }
}

async function loadConnections() {
  const el = document.getElementById("connHealthBody");
  try {
    const d = await getJson("/health/connections");
    const entries = Object.entries(d);
    if (!entries.length) {
      paint(el, html`<span class="muted">No connections monitored</span>`);
      return;
    }
    paint(
      el,
      html`<dl class="facts connections">
        ${entries.map(([key, v]) => {
          // Key format: "type:environment/name".
          const [, type, name] = key.match(/^([^:]+):(.*)$/) ?? [, "", key];
          return html`<div>
            <dt>
              ${name.replace("/", " / ")}
              <span class="muted">${type === "sql" ? "SQL" : type}</span>
            </dt>
            <dd>
              <span class="status ${v?.is_healthy ? "ok" : "err"}"
                >${v?.is_healthy ? "Healthy" : (v?.last_error ?? "Failed")}</span
              >
            </dd>
          </div>`;
        })}
      </dl>`,
    );
  } catch (e) {
    paint(el, html`<span class="muted">Health endpoint unavailable</span>`);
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
    const d = await getJson("/health/state");
    const envs = d.environments ?? [];
    const totalObjs = envs.reduce((n, e) => n + (e.objects?.length ?? 0), 0);
    document.getElementById("syncCount").textContent =
      `${envs.length} environment${envs.length !== 1 ? "s" : ""} · ${totalObjs} object${totalObjs !== 1 ? "s" : ""}`;

    const rows = envs.flatMap((env) => {
      const objs = env.objects ?? [];
      const header = html`<tr class="sync-env-row">
        <td colspan="4">
          <strong>${env.name}</strong>
          <div class="subtitle muted">
            ${objs.length} object${objs.length !== 1 ? "s" : ""}
          </div>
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
                class="btn btn-ghost btn-sm"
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
    alert("Reset failed. Check that Trignis is running and retry.");
  }
}

onReady(load);
