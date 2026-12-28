function settingItem(label, value, desc) {
  return html`<div class="settings-item">
    <div>
      <div class="settings-item-label">${label}</div>
      ${desc ? html`<div class="settings-item-desc">${desc}</div>` : nothing}
    </div>
    <span class="settings-item-value">${value}</span>
  </div>`;
}

function boolItem(label, value, desc) {
  return settingItem(label, value ? "Enabled" : "Disabled", desc);
}

async function load() {
  try {
    const d = await fetch("/ui/api/settings").then((r) => r.json());
    const g = d.global ?? {};
    const srv = d.server ?? {};
    const log = d.logging ?? {};

    paint(
      document.getElementById("globalSettingsBody"),
      html`${[
        settingItem(
          "Polling Interval",
          g.PollingIntervalSeconds != null
            ? `${g.PollingIntervalSeconds}s`
            : "-",
        ),
        boolItem("Export to File", g.ExportToFile),
        boolItem("Export to API", g.ExportToApi),
        settingItem("Retry Count", g.RetryCount ?? "-"),
        settingItem(
          "Retry Delay",
          g.RetryDelaySeconds != null ? `${g.RetryDelaySeconds}s` : "-",
        ),
        boolItem("Payload Batching", g.EnablePayloadBatching),
        settingItem("Max Records / Batch", g.MaxRecordsPerBatch ?? "-"),
        settingItem(
          "Max Payload Size",
          g.MaxPayloadSizeBytes != null
            ? `${Math.round(g.MaxPayloadSizeBytes / 1024 / 1024)}MB`
            : "-",
        ),
      ]}`,
    );

    paint(
      document.getElementById("serverBody"),
      html`${[
        settingItem("Host", srv.host ?? "-"),
        settingItem("Port", srv.port ?? "-"),
        settingItem(
          "Cache Duration",
          srv.cache_duration_seconds != null
            ? `${srv.cache_duration_seconds}s`
            : "-",
        ),
      ]}`,
    );

    paint(
      document.getElementById("dlqBody"),
      html`${[
        settingItem(
          "Retention",
          g.DeadletterRetentionDays != null
            ? `${g.DeadletterRetentionDays} days`
            : "-",
        ),
        boolItem("Monitor", g.DeadLetterMonitorEnabled),
        settingItem("Threshold", g.DeadLetterThreshold ?? "-"),
        settingItem(
          "Check Interval",
          g.DeadLetterCheckIntervalMinutes != null
            ? `${g.DeadLetterCheckIntervalMinutes}min`
            : "-",
        ),
      ]}`,
    );

    paint(
      document.getElementById("loggingBody"),
      html`${[
        settingItem("Minimum Level", log.min_level ?? "-"),
        settingItem("Sinks", (log.sinks ?? []).join(", ") || "-"),
      ]}`,
    );
  } catch (e) {
    ["globalSettingsBody", "serverBody", "dlqBody", "loggingBody"].forEach(
      (id) => {
        paint(
          document.getElementById(id),
          html`<div class="muted" style="font-size:0.8rem">
            Failed to load: ${e.message}
          </div>`,
        );
      },
    );
  }
}

onReady(load);
