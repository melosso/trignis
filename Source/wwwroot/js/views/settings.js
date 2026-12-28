function settingItem(label, value, hint) {
  return html`<div class="settings-item">
    <div>
      ${label}
      <p class="muted">${hint}</p>
    </div>
    <span class="muted">${value}</span>
  </div>`;
}

function boolItem(label, value, hint) {
  return settingItem(label, value ? "Enabled" : "Disabled", hint);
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
          "Time between two checks for changes.",
        ),
        boolItem(
          "Export to file",
          g.ExportToFile,
          "Write changes to JSON files.",
        ),
        boolItem(
          "Export to API",
          g.ExportToApi,
          "Send changes to the configured HTTP endpoints and queues.",
        ),
        settingItem(
          "Retry count",
          g.RetryCount ?? "-",
          "Extra attempts before a failed export becomes a dead letter.",
        ),
        settingItem(
          "Retry delay",
          g.RetryDelaySeconds != null ? `${g.RetryDelaySeconds}s` : "-",
          "Time between two attempts.",
        ),
        boolItem(
          "Payload batching",
          g.EnablePayloadBatching,
          "Split large exports into batches.",
        ),
        settingItem(
          "Max records per batch",
          g.MaxRecordsPerBatch ?? "-",
          "Largest number of rows in one batch.",
        ),
        settingItem(
          "Max payload size",
          g.MaxPayloadSizeBytes != null
            ? `${Math.round(g.MaxPayloadSizeBytes / 1024 / 1024)} MB`
            : "-",
          "Largest request sent to an HTTP endpoint. Larger ones become dead letters.",
        ),
      ]}`,
    );

    paint(
      document.getElementById("serverBody"),
      html`${[
        settingItem(
          "Version",
          (srv.version ?? "-").split("+")[0],
          "Installed release of Trignis.",
        ),
        settingItem(
          "Host",
          srv.host ?? "-",
          "Network address Trignis listens on. * accepts every address.",
        ),
        settingItem(
          "Port",
          srv.port ?? "-",
          "Used by this dashboard and the health checks.",
        ),
        settingItem(
          "Cache duration",
          srv.cache_duration_seconds != null
            ? `${srv.cache_duration_seconds}s`
            : "-",
          "How long a health check result is reused.",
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
          "Older dead letters are deleted automatically.",
        ),
        boolItem(
          "Monitor",
          g.DeadLetterMonitorEnabled,
          "Log a warning when too many dead letters are waiting.",
        ),
        settingItem(
          "Threshold",
          g.DeadLetterThreshold ?? "-",
          "Number of waiting dead letters that triggers the warning.",
        ),
        settingItem(
          "Check interval",
          g.DeadLetterCheckIntervalMinutes != null
            ? `${g.DeadLetterCheckIntervalMinutes} min`
            : "-",
          "Time between two counts of the waiting dead letters.",
        ),
      ]}`,
    );

    paint(
      document.getElementById("loggingBody"),
      html`${[
        settingItem(
          "Minimum level",
          log.min_level ?? "-",
          "Less important messages are not written.",
        ),
        settingItem(
          "Outputs",
          (log.sinks ?? []).join(", ") || "-",
          "Where log messages are written.",
        ),
      ]}`,
    );
  } catch (e) {
    ["globalSettingsBody", "serverBody", "dlqBody", "loggingBody"].forEach(
      (id) => {
        paint(
          document.getElementById(id),
          html`<div class="muted">
            Could not load the settings: ${e.message}
          </div>`,
        );
      },
    );
  }
}

onReady(load);
