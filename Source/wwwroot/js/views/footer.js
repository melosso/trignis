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

getJson("/ui/api/overview")
  .then((d) => {
    const v = (d.version ?? "").split("+")[0];
    if (d.auth_enabled === false)
      document.querySelector(".btn-logout")?.remove();
    document.getElementById("sidebarVersion").textContent = v ? `v${v}` : "";
  })
  .catch(() => {});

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
