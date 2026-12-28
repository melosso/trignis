function fmt(v, suffix = "") {
  return v != null ? `${v}${suffix}` : html`<span class="muted">-</span>`;
}

function renderEnv(env, idx) {
  const resumeIcon = html`<svg
    width="14"
    height="14"
    viewBox="0 0 24 24"
    fill="none"
    stroke="currentColor"
    stroke-width="2"
    stroke-linecap="round"
    stroke-linejoin="round"
    aria-hidden="true"
  >
    <polygon points="6 3 20 12 6 21 6 3" />
  </svg>`;
  const pauseIcon = html`<svg
    width="14"
    height="14"
    viewBox="0 0 24 24"
    fill="none"
    stroke="currentColor"
    stroke-width="2"
    stroke-linecap="round"
    stroke-linejoin="round"
    aria-hidden="true"
  >
    <rect x="14" y="4" width="4" height="16" rx="1" />
    <rect x="6" y="4" width="4" height="16" rx="1" />
  </svg>`;
  const objects = env.tracking_objects ?? [];
  const endpoints = env.api_endpoints ?? [];
  const connKeys = env.connection_string_keys ?? [];
  const s = env.settings ?? {};

  const overrides = [
    s.polling_interval_seconds != null
      ? `Polling: ${s.polling_interval_seconds}s`
      : null,
    s.export_to_file != null
      ? `File export: ${s.export_to_file ? "on" : "off"}`
      : null,
    s.export_to_api != null
      ? `API export: ${s.export_to_api ? "on" : "off"}`
      : null,
    s.retry_count != null ? `Retry: ${s.retry_count}×` : null,
  ].filter(Boolean);

  const objectRows = objects.length
    ? objects.map(
        (o) =>
          html`<tr>
            <td>
              ${o.name}${o.paused ? html` <span class="badge badge-warning">Paused</span>` : nothing}
            </td>
            <td class="muted">${o.table_name}</td>
            <td>
              ${o.database ? html`<span class="pill">${o.database}</span>` : html`<span class="muted">-</span>`}
            </td>
            <td class="col-mono" style="font-size:0.7rem">
              ${o.stored_procedure_name ?? "-"}
            </td>
            <td>
              <span
                class="badge ${o.initial_sync_mode === "Full" ? "badge-info" : "badge-muted"}"
                >${o.initial_sync_mode ?? "Incremental"}</span
              >
            </td>
            <td style="text-align:right">
              ${
                o.paused
                  ? html`<button
                      class="btn-icon"
                      aria-label="Resume this object"
                      data-tippy-content="Resume this object"
                      @click=${() => resumeScope(env.name, o.name)}
                    >
                      ${resumeIcon}
                    </button>`
                  : html`<button
                      class="btn-icon"
                      aria-label="Pause this object"
                      data-tippy-content="Pause this object"
                      @click=${() => askPause(env.name, o.name)}
                    >
                      ${pauseIcon}
                    </button>`
              }
            </td>
          </tr>`,
      )
    : html`<tr>
        <td colspan="6" class="empty-state">No tracking objects</td>
      </tr>`;

  const endpointRows = endpoints.length
    ? endpoints.map(
        (e) =>
          html`<tr>
            <td>
              ${e.key ? html`<span class="badge badge-muted">${e.key}</span>` : html`<span class="muted">-</span>`}
            </td>
            <td>
              <span class="badge badge-info">${e.mq_type || "HTTP"}</span>
            </td>
            <td
              class="col-mono truncate"
              style="max-width:200px"
              title=${e.url ?? ""}
            >
              ${e.mq_type ? "" : (e.url ?? "")}
            </td>
            <td>
              ${e.auth_type ? html`<span class="badge badge-muted">${e.auth_type}</span>` : nothing}
            </td>
          </tr>`,
      )
    : html`<tr>
        <td colspan="4" class="empty-state">No endpoints</td>
      </tr>`;

  return html`<div class="accordion" id="acc-${idx}">
    <button class="accordion-trigger" @click=${() => toggleAccordion(idx)}>
      <span class="accordion-trigger-left">
        <span class="badge badge-muted">${env.name}</span>
        ${env.paused ? html`<span class="badge badge-warning">Paused</span>` : nothing}
        ${env.config_error ? html`<span class="badge badge-warning" title=${env.config_error}>Edit rejected, running previous config</span>` : nothing}
        ${env.provider && env.provider !== "mssql" ? html`<span class="pill">${env.provider}</span>` : nothing}
        <span
          style="font-size:0.8rem;font-weight:400;color:hsl(var(--muted-foreground))"
          >${objects.length} objects · ${endpoints.length} endpoints</span
        >
      </span>
      <svg
        class="accordion-chevron"
        width="14"
        height="14"
        viewBox="0 0 24 24"
        fill="none"
        stroke="currentColor"
        stroke-width="2"
        stroke-linecap="round"
        stroke-linejoin="round"
      >
        <polyline points="9 18 15 12 9 6" />
      </svg>
    </button>
    <div class="accordion-body">
      <div class="accordion-section">
        <div class="accordion-section-title">Status</div>
        <div class="flex items-center gap-2" style="flex-wrap:wrap">
          ${
            env.paused
              ? html`<span class="badge badge-warning">Paused</span>
                  <span class="muted" style="font-size:0.8rem"
                    >Changes are accumulating in the source database and nothing
                    is being exported.</span
                  >
                  <button
                    class="btn btn-primary ml-auto"
                    @click=${() => resumeScope(env.name, null)}
                  >
                    Resume environment
                  </button>`
              : html`<span class="badge badge-success">Running</span>
                  <span class="muted" style="font-size:0.8rem"
                    >Polling every
                    ${fmt(s.polling_interval_seconds ?? null, "s")} and
                    exporting normally.</span
                  >
                  <button
                    class="btn btn-outline ml-auto"
                    @click=${() => askPause(env.name, null)}
                  >
                    Pause environment
                  </button>`
          }
        </div>
      </div>

      <div class="accordion-section">
        <div class="accordion-section-title">Connection Strings</div>
        <div class="pill-list">
          ${connKeys.length ? connKeys.map((k) => html`<span class="pill">${k}</span>`) : html`<span class="muted" style="font-size:0.8rem">None</span>`}
        </div>
      </div>

      ${
        overrides.length
          ? html`<div class="accordion-section">
              <div class="accordion-section-title">Overrides</div>
              <div class="pill-list">
                ${overrides.map((o) => html`<span class="pill">${o}</span>`)}
              </div>
            </div>`
          : nothing
      }

      <div class="accordion-section">
        <div class="accordion-section-title">
          Tracking Objects (${objects.length})
        </div>
        <div class="table-wrapper" style="border:none;border-radius:0">
          <div class="scroll-area" style="max-height:260px">
            <table>
              <thead>
                <tr>
                  <th>Name</th>
                  <th>Table</th>
                  <th>Database</th>
                  <th>Stored Procedure</th>
                  <th>Sync Mode</th>
                  <th></th>
                </tr>
              </thead>
              <tbody>
                ${objectRows}
              </tbody>
            </table>
          </div>
        </div>
      </div>

      <div class="accordion-section">
        <div class="accordion-section-title">
          API Endpoints (${endpoints.length})
        </div>
        <div class="table-wrapper" style="border:none;border-radius:0">
          <div class="scroll-area" style="max-height:220px">
            <table>
              <thead>
                <tr>
                  <th>Key</th>
                  <th>Type</th>
                  <th>URL / Target</th>
                  <th>Auth</th>
                </tr>
              </thead>
              <tbody>
                ${endpointRows}
              </tbody>
            </table>
          </div>
        </div>
      </div>
    </div>
  </div>`;
}

function toggleAccordion(idx) {
  const el = document.getElementById(`acc-${idx}`);
  el.classList.toggle("open");
}

let authEnabled = true;
fetch("/ui/api/overview")
  .then((r) => r.json())
  .then((d) => {
    authEnabled = d.auth_enabled !== false;
    // With no passphrase configured there is nothing to step up to, so do not ask for one.
    document.getElementById("pausePassphraseRow").style.display = authEnabled
      ? ""
      : "none";
  })
  .catch(() => {});

let pauseTargetScope = null;
let pauseOpener = null;

function askPause(environment, objectName) {
  pauseOpener = document.activeElement;
  pauseTargetScope = { environment, object: objectName };
  document.getElementById("pauseTarget").textContent = objectName
    ? `${objectName} in ${environment}`
    : `the whole ${environment} environment`;
  document.getElementById("pauseReason").value = "";
  document.getElementById("pausePassphrase").value = "";
  document.getElementById("pauseError").style.display = "none";
  document.getElementById("pauseBackdrop").classList.add("open");
  document.getElementById("pauseDialog").style.display = "block";
  (authEnabled
    ? document.getElementById("pausePassphrase")
    : document.getElementById("pauseReason")
  ).focus();
}

function closePause() {
  if (!pauseTargetScope) return;
  pauseTargetScope = null;
  document.getElementById("pauseBackdrop").classList.remove("open");
  document.getElementById("pauseDialog").style.display = "none";
  // Send focus back to whatever opened the dialog, so keyboard users do not land at the top.
  pauseOpener?.focus();
  pauseOpener = null;
}

// Only while the dialog is open: an unguarded handler would swallow Escape for the whole page.
document.addEventListener("keydown", (e) => {
  if (!pauseTargetScope) return;

  if (e.key === "Escape") {
    e.preventDefault();
    closePause();
    return;
  }

  // Enter confirms from either field, but never from the Cancel button.
  if (e.key === "Enter" && e.target.tagName === "INPUT") {
    e.preventDefault();
    confirmPause();
  }
});

async function confirmPause() {
  if (!pauseTargetScope) return;

  const btn = document.getElementById("pauseConfirm");
  const err = document.getElementById("pauseError");
  btn.disabled = true;

  try {
    const res = await postJson("/ui/api/pause", {
      ...pauseTargetScope,
      reason: document.getElementById("pauseReason").value || null,
      passphrase: document.getElementById("pausePassphrase").value,
    });

    if (!res.ok) {
      const body = await res.json().catch(() => ({}));
      err.textContent = body.error ?? `Failed with status ${res.status}`;
      err.style.display = "block";
      return;
    }

    closePause();
    await load();
  } catch (e) {
    err.textContent = e.message;
    err.style.display = "block";
  } finally {
    btn.disabled = false;
  }
}

async function resumeScope(environment, objectName) {
  const res = await postJson("/ui/api/resume", {
    environment,
    object: objectName,
  });
  if (!res.ok) {
    const body = await res.json().catch(() => ({}));
    alert(body.error ?? `Failed to resume (status ${res.status})`);
    return;
  }
  await load();
}

async function load() {
  const list = document.getElementById("envList");
  try {
    const envs = await fetch("/ui/api/environments").then((r) => r.json());
    const arr = Array.isArray(envs) ? envs : [];
    document.getElementById("envCount").textContent =
      `${arr.length} environment${arr.length !== 1 ? "s" : ""}`;
    paint(
      list,
      arr.length
        ? html`${arr.map((env, i) => renderEnv(env, i))}`
        : html`<div class="muted" style="font-size:0.875rem">
            No environments configured
          </div>`,
    );
  } catch (e) {
    paint(
      list,
      html`<div class="muted" style="font-size:0.875rem">
        Failed to load environments: ${e.message}
      </div>`,
    );
  }
}

onReady(load);
