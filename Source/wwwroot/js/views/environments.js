// Open cards stay open after a reload of the list.
const openEnvironments = new Set();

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

  const count = (n, noun) => `${n} ${noun}${n !== 1 ? "s" : ""}`;
  const summary = [
    env.provider && env.provider !== "mssql" ? env.provider : null,
    count(objects.length, "object"),
    count(endpoints.length, "endpoint"),
  ]
    .filter(Boolean)
    .join(" · ");

  const objectRows = objects.length
    ? objects.map(
        (o) =>
          html`<tr>
            <td>
              ${o.name}${o.paused ? html` <span class="badge badge-warning">Paused</span>` : nothing}
            </td>
            <td class="muted">${o.table_name}</td>
            <td class="muted">${o.database || "-"}</td>
            <td class="col-mono" style="font-size:0.7rem">
              ${o.stored_procedure_name ?? "-"}
            </td>
            <td class="muted">${o.initial_sync_mode ?? "Incremental"}</td>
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
            <td>${e.key || "-"}</td>
            <td class="muted">${e.mq_type || "HTTP"}</td>
            <td
              class="col-mono truncate"
              style="max-width:200px"
              title=${e.url ?? ""}
            >
              ${e.mq_type ? "" : (e.url ?? "")}
            </td>
            <td class="muted">${e.auth_type || "-"}</td>
          </tr>`,
      )
    : html`<tr>
        <td colspan="4" class="empty-state">No endpoints</td>
      </tr>`;

  const open = openEnvironments.has(env.name);
  return html`<div class="accordion ${open ? "open" : ""}">
    <button
      class="accordion-trigger"
      aria-expanded=${open}
      aria-controls="env-${idx}"
      @click=${(e) => toggleAccordion(env.name, e.currentTarget)}
    >
      <span class="accordion-trigger-left">
        <span>${env.name}</span>
        ${env.paused ? html`<span class="badge badge-warning">Paused</span>` : nothing}
        ${env.config_error ? html`<span class="badge badge-warning" title=${env.config_error}>Edit rejected, running previous config</span>` : nothing}
        <span
          style="font-size:0.8rem;font-weight:400;color:hsl(var(--muted-foreground))"
          >${summary}</span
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
    <div class="accordion-body" id="env-${idx}">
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
                    >${s.polling_interval_seconds != null ? `Polling every ${s.polling_interval_seconds}s` : "Polling"}
                    and exporting normally.</span
                  >
                  <button
                    class="btn btn-outline ml-auto"
                    @click=${() => askPause(env.name, null)}
                  >
                    Pause environment
                  </button>`
          }
        </div>
        ${env.config_error ? html`<div class="field-error">${env.config_error}</div>` : nothing}
      </div>

      <div class="accordion-section">
        <div class="accordion-section-title">Connection Strings</div>
        <div style="font-size:0.8125rem">${connKeys.join(", ") || "None"}</div>
      </div>

      ${
        overrides.length
          ? html`<div class="accordion-section">
              <div class="accordion-section-title">Overrides</div>
              <div style="font-size:0.8125rem">${overrides.join(" · ")}</div>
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

function toggleAccordion(name, trigger) {
  const open = trigger.parentElement.classList.toggle("open");
  trigger.setAttribute("aria-expanded", open);
  if (open) openEnvironments.add(name);
  else openEnvironments.delete(name);
}

let authEnabled = true;
getJson("/ui/api/overview")
  .then((d) => {
    authEnabled = d.auth_enabled !== false;
    // With no passphrase configured there is nothing to step up to, so do not ask for one.
    document.getElementById("pausePassphraseRow").style.display = authEnabled
      ? ""
      : "none";
  })
  .catch(() => {});

let pauseTargetScope = null;

function askPause(environment, objectName) {
  pauseTargetScope = { environment, object: objectName };
  document.getElementById("pauseTarget").textContent = objectName
    ? `${objectName} in ${environment}`
    : `the whole ${environment} environment`;
  document.getElementById("pauseReason").value = "";
  document.getElementById("pausePassphrase").value = "";
  document.getElementById("pauseError").style.display = "none";
  document.getElementById("pauseDialog").showModal();
  (authEnabled
    ? document.getElementById("pausePassphrase")
    : document.getElementById("pauseReason")
  ).focus();
}

function closePause() {
  document.getElementById("pauseDialog").close();
}

async function confirmPause() {
  if (!pauseTargetScope) return;

  const btn = document.getElementById("pauseConfirm");
  if (btn.disabled) return;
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
    err.textContent = "Pause failed. Check that Trignis is running and retry.";
    err.style.display = "block";
  } finally {
    btn.disabled = false;
  }
}

async function resumeScope(environment, objectName) {
  try {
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
  } catch {
    alert("Resume failed. Check that Trignis is running and retry.");
  }
}

async function load() {
  const list = document.getElementById("envList");
  try {
    const envs = await getJson("/ui/api/environments");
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
