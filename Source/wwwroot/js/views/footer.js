// One delegated instance: rows are re-rendered, so per-element tooltips would be lost.
tippy.delegate(document.body, {
  target: "[data-tippy-content]",
  arrow: false,
  delay: [300, 0],
  offset: [0, 6],
});

function postJson(url, body) {
  return fetch(url, {
    method: "POST",
    credentials: "include",
    headers: {
      "Content-Type": "application/json",
      "X-CSRF-Token": csrfToken(),
    },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
}

document.querySelectorAll(".nav-item").forEach((a) => {
  if (a.getAttribute("href") === window.location.pathname) {
    a.classList.add("active");
    a.setAttribute("aria-current", "page");
  }
});

function showOverview(d) {
  if (d.auth_enabled === false) document.querySelector(".btn-logout")?.remove();
  const v = (d.version ?? "").split("+")[0];
  document.getElementById("appVersion").textContent = v ? `v${v}` : "";
  const count = document.getElementById("navDeadLetters");
  const total = d.dead_letters?.total ?? 0;
  count.textContent = total > 999 ? "999+" : total;
  count.hidden = !total;
  showActiveTab();
}

// Narrow screens scroll the tabs. The count changes their width.
function showActiveTab() {
  document
    .querySelector(".nav-item.active")
    ?.scrollIntoView({ block: "nearest", inline: "center" });
}
showActiveTab();

function loadNav() {
  return getJson("/ui/api/overview")
    .then(showOverview)
    .catch(() => {});
}
loadNav();

// A click on the backdrop targets the dialog itself.
document.addEventListener("click", (e) => {
  if (e.target.tagName === "DIALOG") e.target.close();
});

function logout() {
  fetch("/ui/api/auth/logout", {
    method: "POST",
    credentials: "include",
  }).finally(() => {
    window.location.href = "/ui/login";
  });
}
