function settingItem(label, value) {
  return html`<div class="settings-item">
    <span>${label}</span>
    <span class="muted">${value}</span>
  </div>`;
}

function boolItem(label, value) {
  return settingItem(label, value ? "Enabled" : "Disabled");
}

async function load() {
  try {
    const d = await getJson("/ui/api/settings");
    const g = d.global ?? {};
    const srv = d.server ?? {};
    const log = d.logging ?? {};

    paint(
      document.getElementById("globalSettingsBody"),
      html`${[
        settingItem(
          "Polling interval",
          g.PollingIntervalSeconds != null
            ? `${g.PollingIntervalSeconds}s`
            : "-",
        ),
        boolItem("Export to file", g.ExportToFile),
        boolItem("Export to API", g.ExportToApi),
        settingItem("Retry count", g.RetryCount ?? "-"),
        settingItem(
          "Retry delay",
          g.RetryDelaySeconds != null ? `${g.RetryDelaySeconds}s` : "-",
        ),
        boolItem("Payload batching", g.EnablePayloadBatching),
        settingItem("Max records per batch", g.MaxRecordsPerBatch ?? "-"),
        settingItem(
          "Max payload size",
          g.MaxPayloadSizeBytes != null
            ? `${Math.round(g.MaxPayloadSizeBytes / 1024 / 1024)} MB`
            : "-",
        ),
      ]}`,
    );

    paint(
      document.getElementById("serverBody"),
      html`${[
        settingItem("Version", (srv.version ?? "-").split("+")[0]),
        settingItem("Host", srv.host ?? "-"),
        settingItem("Port", srv.port ?? "-"),
        settingItem(
          "Cache duration",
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
          "Check interval",
          g.DeadLetterCheckIntervalMinutes != null
            ? `${g.DeadLetterCheckIntervalMinutes} min`
            : "-",
        ),
      ]}`,
    );

    paint(
      document.getElementById("loggingBody"),
      html`${[
        settingItem("Minimum level", log.min_level ?? "-"),
        settingItem("Sinks", (log.sinks ?? []).join(", ") || "-"),
      ]}`,
    );
  } catch (e) {
    ["globalSettingsBody", "serverBody", "dlqBody", "loggingBody"].forEach(
      (id) => {
        paint(
          document.getElementById(id),
          html`<div class="muted">Failed to load: ${e.message}</div>`,
        );
      },
    );
  }
}

onReady(load);
