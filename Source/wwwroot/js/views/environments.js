let environments = [];

const count = (n, noun) => `${n} ${noun}${n !== 1 ? "s" : ""}`;
const environmentUrl = (name) => `#${encodeURIComponent(name)}`;

// The URL hash selects one environment.
function selectedEnvironment() {
  try {
    const name = decodeURIComponent(location.hash.slice(1));
    return environments.find((e) => e.name === name);
  } catch {
    // Malformed percent encoding.
    return undefined;
  }
}

function envStatus(env) {
  if (env.paused) return html`<span class="status warn">Paused</span>`;
  if (env.config_error)
    return html`<span class="status warn" title=${env.config_error}
      >Edit rejected</span
    >`;
  const paused = env.tracking_objects.filter((o) => o.paused).length;
  return paused
    ? html`<span class="status warn"
        >${paused} of ${env.tracking_objects.length} paused</span
      >`
    : html`<span class="status ok">Running</span>`;
}

function renderList() {
  document.getElementById("envTitle").textContent = "Environments";
  document.getElementById("envCount").textContent = count(
    environments.length,
    "environment",
  );
  paint(document.getElementById("envActions"), nothing);
  paint(
    document.getElementById("envList"),
    environments.length
      ? html`<div class="scroll-area">
          <table>
            <thead>
              <tr>
                <th>Name</th>
                <th>Status</th>
                <th>Provider</th>
                <th>Tracking objects</th>
                <th>Endpoints</th>
              </tr>
            </thead>
            <tbody>
              ${environments.map(
                (env) =>
                  html`<tr
                    class="clickable"
                    @click=${() => (location.hash = environmentUrl(env.name))}
                  >
                    <td>
                      <a class="row-link" href=${environmentUrl(env.name)}
                        >${env.name}</a
                      >
                    </td>
                    <td>${envStatus(env)}</td>
                    <td class="muted">${env.provider ?? "mssql"}</td>
                    <td class="muted">${env.tracking_objects.length}</td>
                    <td class="muted">${env.api_endpoints.length}</td>
                  </tr>`,
              )}
            </tbody>
          </table>
        </div>`
      : html`<div class="empty-state">No environments configured</div>`,
  );
}

function objectRow(env, o) {
  const label = o.paused ? "Resume this object" : "Pause this object";
  const toggle = () =>
    o.paused ? resumeScope(env.name, o.name) : askPause(env.name, o.name);
  return html`<tr>
    <td>${o.name}</td>
    <td>
      <span class="status ${o.paused || env.paused ? "warn" : "ok"}"
        >${o.paused || env.paused ? "Paused" : "Running"}</span
      >
    </td>
    <td class="muted">${o.table_name}</td>
    <td class="muted">${o.database || "-"}</td>
    <td class="muted mono">${o.stored_procedure_name ?? "-"}</td>
    <td class="muted">${o.initial_sync_mode ?? "Incremental"}</td>
    <td class="col-action">
      <button
        class="btn-icon"
        aria-label=${label}
        data-tippy-content=${label}
        @click=${toggle}
      >
        <svg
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
          <path
            d=${o.paused ? "M6 3 20 12 6 21Z" : "M14 4h4v16h-4zM6 4h4v16H6z"}
          />
        </svg>
      </button>
    </td>
  </tr>`;
}

function renderDetail(env) {
  const s = env.settings ?? {};
  const objects = env.tracking_objects;
  const endpoints = env.api_endpoints;
  const onOff = (value) => (value ? "On" : "Off");

  // Values set in the environment file. The rest use the global settings.
  const facts = [
    ["Provider", env.provider ?? "mssql"],
    ["Databases", (env.connection_string_keys ?? []).join(", ") || "None"],
    s.polling_interval_seconds != null && [
      "Polling",
      `Every ${s.polling_interval_seconds}s`,
    ],
    s.export_to_file != null && ["File export", onOff(s.export_to_file)],
    s.export_to_api != null && ["API export", onOff(s.export_to_api)],
    s.retry_count != null && ["Retries", s.retry_count],
  ].filter(Boolean);

  paint(
    document.getElementById("envTitle"),
    html`<a class="crumb" href="#">Environments</a
      ><span class="crumb-sep">/</span>${env.name}`,
  );
  paint(document.getElementById("envCount"), envStatus(env));
  paint(
    document.getElementById("envActions"),
    env.paused
      ? html`<button
          class="btn btn-primary"
          @click=${() => resumeScope(env.name, null)}
        >
          Resume environment
        </button>`
      : html`<button
          class="btn btn-outline"
          @click=${() => askPause(env.name, null)}
        >
          Pause environment
        </button>`,
  );
  paint(
    document.getElementById("envList"),
    html`${
        env.config_error
          ? html`<div class="notice warn">
              <strong>The last edit was rejected.</strong> The previous
              configuration keeps running. ${env.config_error}
            </div>`
          : nothing
      }
      <dl class="facts facts-row">
        ${facts.map(
          ([label, value]) =>
            html`<div>
              <dt>${label}</dt>
              <dd>${value}</dd>
            </div>`,
        )}
      </dl>

      <section>
        <div class="section-header">
          <div>
            <h2>Tracking objects</h2>
            <div class="subtitle muted">${count(objects.length, "object")}</div>
          </div>
        </div>
        <div class="scroll-area">
          <table>
            <thead>
              <tr>
                <th>Name</th>
                <th>Status</th>
                <th>Table</th>
                <th>Database</th>
                <th>Stored procedure</th>
                <th>Initial sync</th>
                <th></th>
              </tr>
            </thead>
            <tbody>
              ${
                objects.length
                  ? objects.map((o) => objectRow(env, o))
                  : html`<tr>
                      <td colspan="7" class="empty-state">
                        No tracking objects
                      </td>
                    </tr>`
              }
            </tbody>
          </table>
        </div>
      </section>

      <section>
        <div class="section-header">
          <div>
            <h2>Endpoints</h2>
            <div class="subtitle muted">
              ${count(endpoints.length, "endpoint")}
            </div>
          </div>
        </div>
        <div class="scroll-area">
          <table>
            <thead>
              <tr>
                <th>Name</th>
                <th>Type</th>
                <th>URL</th>
                <th>Authentication</th>
              </tr>
            </thead>
            <tbody>
              ${
                endpoints.length
                  ? endpoints.map(
                      (e) =>
                        html`<tr>
                          <td>${e.key || "-"}</td>
                          <td class="muted">${e.mq_type || "HTTP"}</td>
                          <td class="muted mono">
                            ${e.mq_type ? "-" : (e.url ?? "-")}
                          </td>
                          <td class="muted">${e.auth_type || "None"}</td>
                        </tr>`,
                    )
                  : html`<tr>
                      <td colspan="4" class="empty-state">No endpoints</td>
                    </tr>`
              }
            </tbody>
          </table>
        </div>
      </section>`,
  );
}

function renderPage() {
  const env = selectedEnvironment();
  if (env) renderDetail(env);
  else renderList();
}

window.addEventListener("hashchange", () => {
  renderPage();
  document.getElementById("envTitle").focus();
});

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
  try {
    const data = await getJson("/ui/api/environments");
    environments = (Array.isArray(data) ? data : []).map((env) => ({
      ...env,
      tracking_objects: env.tracking_objects ?? [],
      api_endpoints: env.api_endpoints ?? [],
    }));
    renderPage();
  } catch (e) {
    paint(
      document.getElementById("envList"),
      html`<div class="notice err">
        Failed to load environments: ${e.message}
      </div>`,
    );
  }
}

onReady(load);
