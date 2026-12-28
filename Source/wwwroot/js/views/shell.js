// Lit escapes interpolations; replaces all children.
function paint(el, template) {
  const fragment = document.createDocumentFragment();
  render(template, fragment);
  el.replaceChildren(fragment);
}

// Views render after the lit module loads.
function onReady(fn) {
  document.addEventListener("DOMContentLoaded", fn, { once: true });
}

// Expired session: API calls return 401.
const fetchOnce = window.fetch;
window.fetch = async (...args) => {
  const res = await fetchOnce(...args);
  if (res.status === 401) window.location.href = "/ui/login";
  return res;
};

// Throws on an error status and on an error body.
async function getJson(url) {
  const res = await fetch(url);
  const data = await res.json().catch(() => null);
  if (!res.ok || !data || data.error)
    throw new Error(data?.error ?? `server returned status ${res.status}`);
  return data;
}

// Double-submit: echo the session CSRF cookie back in a header. .NET URL-encodes cookie values, so decode to match what the server reads.
function csrfToken() {
  const entry = document.cookie
    .split("; ")
    .find((c) => c.startsWith("trignis_csrf="));
  return entry ? decodeURIComponent(entry.slice("trignis_csrf=".length)) : "";
}

// Browser errors go to the server log, once per message.
const reportedErrors = new Set();
function reportClientError(message, source) {
  const text = String(message ?? "Unknown error").slice(0, 500);
  if (reportedErrors.has(text) || reportedErrors.size >= 20) return;
  reportedErrors.add(text);
  fetchOnce("/ui/api/client-errors", {
    method: "POST",
    credentials: "include",
    keepalive: true,
    headers: {
      "Content-Type": "application/json",
      "X-CSRF-Token": csrfToken(),
    },
    body: JSON.stringify({
      message: text,
      source: String(source ?? "").slice(0, 500),
      page: location.pathname,
    }),
  }).catch(() => {});
}
window.addEventListener("error", (e) =>
  reportClientError(e.message, `${e.filename}:${e.lineno}:${e.colno}`),
);
window.addEventListener("unhandledrejection", (e) =>
  reportClientError(e.reason?.message ?? e.reason, "unhandledrejection"),
);
// Report-only Trusted Types: violations arrive here.
document.addEventListener("securitypolicyviolation", (e) =>
  reportClientError(
    `CSP ${e.disposition} ${e.effectiveDirective}: ${e.sample || e.blockedURI}`,
    `${e.sourceFile}:${e.lineNumber}`,
  ),
);
