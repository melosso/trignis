async function signIn() {
  const key = document.getElementById("apiKeyInput").value;
  const btn = document.getElementById("signInBtn");
  const err = document.getElementById("authError");
  if (btn.disabled) return;
  if (!key) {
    err.textContent = "Enter your admin API key.";
    err.style.display = "block";
    return;
  }
  err.style.display = "none";
  btn.classList.add("is-loading");
  btn.disabled = true;
  try {
    // One-time token, issued per attempt and consumed by a successful sign-in
    const { csrf } = await fetch("/ui/api/auth/csrf", {
      credentials: "include",
    }).then((r) => r.json());

    const r = await fetch("/ui/api/auth", {
      method: "POST",
      credentials: "include",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ apiKey: key, csrf }),
    });
    if (r.ok) {
      window.location.href = "/ui/dashboard";
    } else {
      // 429 carries a lockout message worth showing verbatim
      const body = await r.json().catch(() => null);
      err.textContent =
        body?.error ?? `Sign-in failed with status ${r.status}. Try again.`;
      err.style.display = "block";
      btn.classList.remove("is-loading");
      btn.disabled = false;
      document.getElementById("apiKeyInput").focus();
    }
  } catch (e) {
    err.textContent =
      "Connection failed. Check that Trignis is running and retry.";
    err.style.display = "block";
    btn.classList.remove("is-loading");
    btn.disabled = false;
  }
}
