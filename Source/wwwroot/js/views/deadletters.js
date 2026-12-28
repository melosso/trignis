let currentPage = 1;
let totalPages = 1;
let debounceTimer = null;
const knownObjects = new Set();

function debounceLoad() {
  clearTimeout(debounceTimer);
  debounceTimer = setTimeout(() => load(1), 350);
}

async function load(page = 1) {
  currentPage = page;
  const search = document.getElementById("searchInput").value;
  const objectFilter = document.getElementById("objectFilter").value;
  const pageSize = document.getElementById("pageSizeSelect").value;

  const params = new URLSearchParams({ page, pageSize });
  if (search) params.set("search", search);
  if (objectFilter) params.set("objectFilter", objectFilter);

  const body = document.getElementById("tableBody");
  paint(
    body,
    html`<tr>
      <td colspan="5" class="empty-state muted">Loading…</td>
    </tr>`,
  );

  try {
    const d = await fetch(`/ui/api/deadletters?${params}`).then((r) =>
      r.json(),
    );
    totalPages = d.total_pages ?? 1;
    const total = d.total ?? 0;

    document.getElementById("totalCount").textContent = `${total} total`;
    document.getElementById("pageInfo").textContent = total
      ? `${(page - 1) * pageSize + 1}–${Math.min(page * pageSize, total)} of ${total}`
      : "0 results";
    document.getElementById("prevBtn").disabled = page <= 1;
    document.getElementById("nextBtn").disabled = page >= totalPages;

    // Populate object filter
    (d.data ?? []).forEach((row) => {
      if (
        row.tracking_object_name &&
        !knownObjects.has(row.tracking_object_name)
      ) {
        knownObjects.add(row.tracking_object_name);
        const sel = document.getElementById("objectFilter");
        const opt = document.createElement("option");
        opt.value = row.tracking_object_name;
        opt.textContent = row.tracking_object_name;
        sel.appendChild(opt);
      }
    });

    if (!d.data?.length) {
      paint(
        body,
        html`<tr>
          <td colspan="5" class="empty-state">No dead letters found</td>
        </tr>`,
      );
      return;
    }

    paint(
      body,
      html`${d.data.map(
        (row) =>
          html`<tr class="clickable" @click=${() => openDrawer(row)}>
            <td class="muted">${row.id}</td>
            <td>
              <span class="badge badge-muted">${row.tracking_object_name}</span>
            </td>
            <td class="muted">${row.database_name}</td>
            <td
              style="max-width:300px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:hsl(var(--destructive));font-size:0.8rem"
            >
              ${row.error_message}
            </td>
            <td class="muted">${row.timestamp ?? "-"}</td>
          </tr>`,
      )}`,
    );
  } catch (e) {
    paint(
      body,
      html`<tr>
        <td colspan="5" class="empty-state">Error: ${e.message}</td>
      </tr>`,
    );
  }
}

// What the automatic replay is going to do with this row, in words
function retryStatus(row) {
  const attempts = row.attempts ?? 0;
  const max = row.max_attempts ?? 0;
  if (max > 0 && attempts >= max)
    return `Gave up after ${attempts} attempt(s). Replay it manually once the destination is fixed.`;
  const next = row.next_attempt
    ? `, next try at ${String(row.next_attempt).slice(0, 19)} UTC`
    : ", due now";
  return `Attempt ${attempts} of ${max}${next}`;
}

function openDrawer(row) {
  const body = document.getElementById("drawerBody");

  let prettyPayload = row.data ?? "";
  try {
    prettyPayload = JSON.stringify(JSON.parse(row.data), null, 2);
  } catch (e) {}

  paint(
    body,
    html` <div class="drawer-field">
        <label>ID</label>
        <div class="drawer-field-value">${row.id}</div>
      </div>
      <div class="drawer-field">
        <label>Object</label>
        <div class="drawer-field-value">${row.tracking_object_name}</div>
      </div>
      <div class="drawer-field">
        <label>Database</label>
        <div class="drawer-field-value">${row.database_name}</div>
      </div>
      <div class="drawer-field">
        <label>Source Key</label>
        <div class="drawer-field-value">${row.source_key}</div>
      </div>
      <div class="drawer-field">
        <label>Timestamp</label>
        <div class="drawer-field-value">${row.timestamp ?? "-"}</div>
      </div>
      <div class="drawer-field">
        <label>Error</label>
        <div
          class="drawer-field-value"
          style="color:hsl(var(--destructive));font-size:0.8125rem"
        >
          ${row.error_message}
        </div>
      </div>
      <div class="drawer-field">
        <label>Automatic replay</label>
        <div class="drawer-field-value" style="font-size:0.8125rem">
          ${retryStatus(row)}
        </div>
      </div>
      <div class="drawer-field">
        <label>Failed destinations</label>
        <div class="drawer-field-value" style="font-size:0.8125rem">
          ${row.failed_targets?.join(", ") ?? "all"}
        </div>
      </div>
      <div class="drawer-field">
        <label>Data Hash</label>
        <div class="drawer-field-value col-mono" style="font-size:0.7rem">
          ${row.data_hash}
        </div>
      </div>
      <div class="drawer-field">
        <div
          style="display:flex;align-items:center;justify-content:space-between;margin-bottom:0.375rem"
        >
          <label style="margin:0">Payload</label>
          <button
            class="btn btn-ghost"
            style="height:1.75rem;font-size:0.75rem"
            data-click="copyPayload"
          >
            Copy
          </button>
        </div>
        <div class="code-block" id="drawerPayload">${prettyPayload}</div>
      </div>
      <div class="drawer-field" style="display:flex;gap:0.5rem">
        <button
          class="btn btn-outline"
          id="replayBtn"
          @click=${() => replayDeadLetter(row.id)}
        >
          Replay
        </button>
        <button
          class="btn btn-ghost"
          id="discardBtn"
          @click=${() => discardDeadLetter(row.id)}
        >
          Discard
        </button>
      </div>
      <div
        id="drawerActionError"
        class="drawer-field"
        style="display:none;color:hsl(var(--destructive));font-size:0.8125rem"
      ></div>`,
  );

  document.getElementById("drawerBackdrop").classList.add("open");
  document.getElementById("drawer").classList.add("open");
}

function copyPayload() {
  const text = document.getElementById("drawerPayload").textContent;
  navigator.clipboard.writeText(text).catch(() => {});
}

function showDrawerError(message) {
  const box = document.getElementById("drawerActionError");
  if (!box) return;
  box.textContent = message;
  box.style.display = "block";
}

async function runDrawerAction(buttonId, url, busyLabel) {
  const btn = document.getElementById(buttonId);
  const original = btn.textContent;
  btn.disabled = true;
  btn.textContent = busyLabel;
  document.getElementById("drawerActionError").style.display = "none";

  try {
    const r = await postJson(url);
    if (r.ok) {
      closeDrawer();
      await load(currentPage);
      return;
    }

    const body = await r.json().catch(() => null);
    // A failed replay lists the destinations that rejected it
    const detail = body?.failures
      ?.map((f) => `${f.target}: ${f.message}`)
      .join("; ");
    showDrawerError(
      detail ? `${body.error} — ${detail}` : (body?.error ?? "Action failed."),
    );
  } catch (e) {
    showDrawerError("Action failed — is the server running?");
  } finally {
    btn.disabled = false;
    btn.textContent = original;
  }
}

function replayDeadLetter(id) {
  runDrawerAction(
    "replayBtn",
    `/ui/api/deadletters/${id}/replay`,
    "Replaying…",
  );
}

function discardDeadLetter(id) {
  if (
    !confirm(
      "Discard this dead letter? The payload is deleted and cannot be replayed.",
    )
  )
    return;
  runDrawerAction(
    "discardBtn",
    `/ui/api/deadletters/${id}/discard`,
    "Discarding…",
  );
}

async function purgeFiltered() {
  const search = document.getElementById("searchInput").value;
  const objectFilter = document.getElementById("objectFilter").value;
  const scope =
    search || objectFilter
      ? "every dead letter matching the current filter"
      : "ALL dead letters";

  if (
    !confirm(`Purge ${scope}? The payloads are deleted and cannot be replayed.`)
  )
    return;

  const params = new URLSearchParams();
  if (search) params.set("search", search);
  if (objectFilter) params.set("objectFilter", objectFilter);

  const btn = document.getElementById("purgeBtn");
  btn.disabled = true;
  try {
    const r = await postJson(`/ui/api/deadletters/purge?${params}`);
    const body = await r.json().catch(() => null);
    if (!r.ok) {
      alert(body?.error ?? "Purge failed.");
      return;
    }
    await load(1);
  } catch (e) {
    alert("Purge failed — is the server running?");
  } finally {
    btn.disabled = false;
  }
}

function closeDrawer() {
  document.getElementById("drawerBackdrop").classList.remove("open");
  document.getElementById("drawer").classList.remove("open");
}

document.addEventListener("keydown", (e) => {
  if (e.key === "Escape") closeDrawer();
});

onReady(() => load(1));

function reloadPage() {
  load(currentPage);
}
function prevPage() {
  load(currentPage - 1);
}
function nextPage() {
  load(currentPage + 1);
}
