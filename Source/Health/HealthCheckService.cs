using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Trignis.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Trignis.Models;

namespace Trignis.Services;

public class HealthCheckService
{
    private readonly ILogger<HealthCheckService> _logger;
    private readonly IConfiguration _config;
    private readonly EnvironmentConfigService _envConfigService;
    private readonly ConnectionHealthCheckService _connectionHealth;
    private readonly MessageQueueService _messageQueues;
    private readonly ExportService _exports;
    private readonly DateTime _startTime;
    private readonly string _version;
    private readonly int _cacheDurationSeconds;
    private volatile CacheEntry? _cache;
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    private sealed record CacheEntry(string Json, DateTime At);

    public HealthCheckService(
        ILogger<HealthCheckService> logger,
        IConfiguration config,
        EnvironmentConfigService envConfigService,
        ConnectionHealthCheckService connectionHealth,
        MessageQueueService messageQueues,
        ExportService exports)
    {
        _logger = logger;
        _config = config;
        _envConfigService = envConfigService;
        _connectionHealth = connectionHealth;
        _messageQueues = messageQueues;
        _exports = exports;
        _startTime = DateTime.UtcNow;
        _version = (typeof(HealthCheckService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];
        _cacheDurationSeconds = _config.GetValue<int>("Health:CacheDurationSeconds", 120);
    }

    public async Task<string> GetHealthStatusAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;

        // Fast path, no lock
        if (IsFresh(_cache, now)) return _cache!.Json;

        // Use semaphore to prevent multiple simultaneous health checks
        await _semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Double-check after acquiring lock; re-read now so the staleness check is accurate
            now = DateTime.UtcNow;
            if (IsFresh(_cache, now)) return _cache!.Json;

            // Perform actual health check
            var uptime = (long)(now - _startTime).TotalSeconds;
            var timestamp = now.ToString("yyyy-MM-ddTHH:mm:ssZ");

            // Check database connectivity
            var (dbStatus, dbResponseTime) = await CheckDatabaseHealthAsync(cancellationToken).ConfigureAwait(false);
            var configuredHttp = _envConfigService.Environments
                .SelectMany(e => (e.ChangeTracking.ApiEndpoints ?? []).Where(ep => string.IsNullOrEmpty(ep.MessageQueueType))
                    .Select(ep => ExportService.HttpHealthKey(e, ep)))
                .ToHashSet();
            var destinations = CheckDestinations(_connectionHealth.GetHealthStatus(), _messageQueues.OpenCircuits(),
                _exports.FailingHttpEndpoints().Where(configuredHttp.Contains).ToList());

            var healthResponse = new
            {
                status = dbStatus == "ok (all)" && destinations.Status == "ok" ? "healthy" : "degraded",
                service = "trignis-service",
                uptime = $"{uptime}s",
                timestamp = timestamp,
                version = _version,
                checks = new
                {
                    database = new
                    {
                        status = dbStatus,
                        response_time_ms = dbResponseTime
                    },
                    destinations = new
                    {
                        status = destinations.Status,
                        unhealthy = destinations.Unhealthy,
                        open_circuits = destinations.OpenCircuits
                    }
                }
            };

            var json = JsonSerializer.Serialize(healthResponse, new JsonSerializerOptions { WriteIndented = true });
            _cache = new CacheEntry(json, now);
            return json;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public sealed record DestinationHealth(string Status, IReadOnlyList<string> Unhealthy, IReadOnlyList<string> OpenCircuits);

    /// <summary>Queue probes, failing HTTP endpoints, open circuits.</summary>
    public static DestinationHealth CheckDestinations(IReadOnlyDictionary<string, ConnectionHealth> connections,
        IReadOnlyList<string> openCircuits, IReadOnlyCollection<string>? failingHttp = null)
    {
        var unhealthy = connections
            .Where(kvp => !kvp.Key.StartsWith("sql:", StringComparison.Ordinal) && !kvp.Value.IsHealthy)
            .Select(kvp => kvp.Key)
            .Concat(failingHttp ?? [])
            .Order().ToList();
        return new DestinationHealth(unhealthy.Count == 0 && openCircuits.Count == 0 ? "ok" : "degraded", unhealthy, openCircuits);
    }

    private bool IsFresh(CacheEntry? entry, DateTime now) =>
        entry != null && (now - entry.At).TotalSeconds < _cacheDurationSeconds;

    private async Task<(string status, long responseTimeMs)> CheckDatabaseHealthAsync(CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();

        var databases = Databases(_envConfigService.Environments);

        if (databases.Count == 0)
        {
            sw.Stop();
            return ("no databases configured", sw.ElapsedMilliseconds);
        }

        var results = await Task.WhenAll(databases.Select(async d =>
        {
            try
            {
                if (string.IsNullOrEmpty(d.ConnectionString))
                    return false;

                // Cancelling a query on a frozen host blocks too.
                await ProbeAsync(d.Provider, d.ConnectionString, cancellationToken).WaitAsync(ProbeTimeout, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Health check failed for database '{Database}': {Message}", d.Name, ex.GetBaseException().Message);
                return false;
            }
        })).ConfigureAwait(false);

        var successCount = results.Count(ok => ok);
        var failCount = results.Length - successCount;

        sw.Stop();

        string status;
        if (failCount == 0)
        {
            status = "ok (all)";
        }
        else if (successCount > 0)
        {
            status = $"degraded ({successCount}/{databases.Count})";
        }
        else
        {
            status = "failed (all)";
        }

        return (status, sw.ElapsedMilliseconds);
    }

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private static async Task ProbeAsync(string? provider, string connectionString, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(ProbeTimeout);
        using var conn = await SqlDialect.Parse(provider).OpenAsync(connectionString, cts.Token).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1";
        cmd.CommandTimeout = 5;
        await cmd.ExecuteScalarAsync(cts.Token).ConfigureAwait(false);
    }

    /// <summary>Databases in use, once per connection: environments may reuse a name for different servers.</summary>
    internal static IReadOnlyList<(string Name, string? Provider, string? ConnectionString)> Databases(IEnumerable<EnvironmentConfig> environments) =>
        environments
            .SelectMany(e => (e.ChangeTracking.TrackingObjects ?? [])
                .Select(t => (Name: t.Database, Provider: (string?)e.Provider, ConnectionString: e.ConnectionStrings.GetValueOrDefault(t.Database))))
            .DistinctBy(d => (d.Provider, d.ConnectionString ?? d.Name))
            .ToList();
}
