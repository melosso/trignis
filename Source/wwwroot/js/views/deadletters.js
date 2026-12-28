let currentPage = 1;
let totalPages = 1;
let debounceTimer = null;
let loadSeq = 0;

function debounceLoad() {
  clearTimeout(debounceTimer);
  debounceTimer = setTimeout(() => load(1), 350);
}

async function load(page = 1) {
  currentPage = page;
  const search = document.getElementById("searchInput").value;
  const objectFilter = document.getElementById("objectFilter").value;
  const pageSize = document.getElementById("pageSizeSelect").value;

  const seq = ++loadSeq;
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
    const d = await getJson(`/ui/api/deadletters?${params}`);
    // A newer request replaces this one.
    if (seq !== loadSeq) return;
    totalPages = d.total_pages ?? 1;
    const total = d.total ?? 0;
    // The last row of a page was removed.
    if (page > 1 && page > totalPages) return load(Math.max(1, totalPages));

    document.getElementById("totalCount").textContent = `${total} total`;
    document.getElementById("pageInfo").textContent = total
      ? `${(page - 1) * pageSize + 1}–${Math.min(page * pageSize, total)} of ${total}`
      : "0 results";
    document.getElementById("prevBtn").disabled = page <= 1;
    document.getElementById("nextBtn").disabled = page >= totalPages;

    const filter = document.getElementById("objectFilter");
    filter.replaceChildren(
      filter.options[0],
      ...(d.objects ?? []).map((name) => new Option(name, name)),
    );
    // Keep the choice after its last row is gone.
    if (objectFilter && !d.objects?.includes(objectFilter))
      filter.add(new Option(objectFilter, objectFilter));
    filter.value = objectFilter;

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
            <td>
              <button class="row-link" aria-label="Open dead letter ${row.id}">
                ${row.id}
              </button>
            </td>
            <td>${row.tracking_object_name}</td>
            <td class="muted">${row.database_name}</td>
            <td
              style="max-width:300px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:hsl(var(--destructive));font-size:0.8rem"
            >
              ${row.error_message}
            </td>
            <td class="muted" style="white-space:nowrap">
              ${row.timestamp ?? "-"}
            </td>
          </tr>`,
      )}`,
    );
  } catch (e) {
    if (seq !== loadSeq) return;
    paint(
      body,
      html`<tr>
        <td colspan="5" class="empty-state">
          Failed to load dead letters: ${e.message}
        </td>
      </tr>`,
    );
  }
}

// What the automatic replay is going to do with this row, in words
function retryStatus(row) {
  const attempts = row.attempts ?? 0;
  const max = row.max_attempts ?? 0;
  if (max <= 0) return "Off. Replay it manually.";
  if (attempts >= max)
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
        <div class="drawer-label">ID</div>
        <div class="drawer-field-value">${row.id}</div>
      </div>
      <div class="drawer-field">
        <div class="drawer-label">Object</div>
        <div class="drawer-field-value">${row.tracking_object_name}</div>
      </div>
      <div class="drawer-field">
        <div class="drawer-label">Database</div>
        <div class="drawer-field-value">${row.database_name}</div>
      </div>
      <div class="drawer-field">
        <div class="drawer-label">Source Key</div>
        <div class="drawer-field-value">${row.source_key}</div>
      </div>
      <div class="drawer-field">
        <div class="drawer-label">Timestamp</div>
        <div class="drawer-field-value">${row.timestamp ?? "-"}</div>
      </div>
      <div class="drawer-field">
        <div class="drawer-label">Error</div>
        <div
          class="drawer-field-value"
          style="color:hsl(var(--destructive));font-size:0.8125rem"
        >
          ${row.error_message}
        </div>
      </div>
      <div class="drawer-field">
        <div class="drawer-label">Automatic replay</div>
        <div class="drawer-field-value" style="font-size:0.8125rem">
          ${retryStatus(row)}
        </div>
      </div>
      <div class="drawer-field">
        <div class="drawer-label">Failed destinations</div>
        <div class="drawer-field-value" style="font-size:0.8125rem">
          ${row.failed_targets?.join(", ") ?? "all"}
        </div>
      </div>
      <div class="drawer-field">
        <div class="drawer-label">Data Hash</div>
        <div class="drawer-field-value col-mono" style="font-size:0.7rem">
          ${row.data_hash}
        </div>
      </div>
      <div class="drawer-field">
        <div
          style="display:flex;align-items:center;justify-content:space-between;margin-bottom:0.375rem"
        >
          <div class="drawer-label" style="margin:0">Payload</div>
          <button
            class="btn btn-ghost"
            style="height:1.75rem;font-size:0.75rem"
            id="copyBtn"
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
        role="alert"
        class="drawer-field"
        style="display:none;color:hsl(var(--destructive));font-size:0.8125rem"
      ></div>`,
  );

  document.getElementById("drawer").showModal();
  body.scrollTop = 0;
}

async function copyPayload() {
  const payload = document.getElementById("drawerPayload");
  const btn = document.getElementById("copyBtn");
  try {
    await navigator.clipboard.writeText(payload.textContent);
    btn.textContent = "Copied";
  } catch {
    // Plain HTTP pages have no clipboard access.
    getSelection().selectAllChildren(payload);
    btn.textContent = "Selected. Press Ctrl+C";
  }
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
  const buttons = ["replayBtn", "discardBtn"].map((id) =>
    document.getElementById(id),
  );
  buttons.forEach((b) => (b.disabled = true));
  btn.textContent = busyLabel;
  document.getElementById("drawerActionError").style.display = "none";

  try {
    const r = await postJson(url);
    if (r.ok) {
      // The drawer can show another row by now.
      if (btn.isConnected) closeDrawer();
      await load(currentPage);
      return;
    }

    if (!btn.isConnected) return;
    const body = await r.json().catch(() => null);
    // A failed replay lists the destinations that rejected it
    const detail = body?.failures
      ?.map((f) => `${f.target}: ${f.message}`)
      .join("; ");
    showDrawerError(
      detail ? `${body.error}. ${detail}` : (body?.error ?? "Action failed."),
    );
  } catch (e) {
    if (btn.isConnected)
      showDrawerError(
        "Action failed. Check that Trignis is running and retry.",
      );
  } finally {
    buttons.forEach((b) => (b.disabled = false));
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
    alert("Purge failed. Check that Trignis is running and retry.");
  } finally {
    btn.disabled = false;
  }
}

function closeDrawer() {
  document.getElementById("drawer").close();
}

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
