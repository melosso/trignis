using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Trignis.Helpers;
using Trignis.Models;

namespace Trignis.Services;

public class DeadLetterService
{
    private readonly ILogger<DeadLetterService> _logger;
    private readonly string _sinkholeConnectionString;

    /// <summary>Connection string of sinkhole.db, for readers outside this service.</summary>
    public string SinkholeConnectionString => _sinkholeConnectionString;
    private readonly int _retentionDays;

    public DeadLetterService(
        ILogger<DeadLetterService> logger,
        IOptions<GlobalSettings> globalSettings,
        IConfiguration? config = null)
    {
        _logger = logger;
        _sinkholeConnectionString = $"Data Source={(config is null ? "sinkhole.db" : DataPaths.Sinkhole(config))}";
        _retentionDays = globalSettings.Value.DeadletterRetentionDays;
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = conn.CreateCommand();
        command.CommandText = @"
            CREATE TABLE IF NOT EXISTS DeadLetters (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                SourceKey TEXT NOT NULL,
                TrackingObjectName TEXT NOT NULL,
                DatabaseName TEXT NOT NULL,
                DataHash TEXT NOT NULL,
                Data TEXT NOT NULL,
                ErrorMessage TEXT NOT NULL,
                Timestamp DATETIME DEFAULT CURRENT_TIMESTAMP,
                EnvironmentName TEXT,
                UNIQUE(SourceKey, DataHash)
            );
            CREATE INDEX IF NOT EXISTS idx_timestamp ON DeadLetters(Timestamp);
        ";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        // Replay requires the environment name. Older rows have a null environment and are not replayable.
        var columnExists = conn.CreateCommand();
        columnExists.CommandText = "SELECT COUNT(*) FROM pragma_table_info('DeadLetters') WHERE name = 'EnvironmentName'";
        if (Convert.ToInt64(await columnExists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) == 0)
        {
            var addColumn = conn.CreateCommand();
            addColumn.CommandText = "ALTER TABLE DeadLetters ADD COLUMN EnvironmentName TEXT";
            await addColumn.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Added EnvironmentName to the dead letter table; existing rows cannot be replayed");
        }

        // Automatic replay state. Existing rows default to zero attempts and are due immediately.
        await AddColumnIfMissingAsync(conn, "Attempts", "INTEGER NOT NULL DEFAULT 0", cancellationToken).ConfigureAwait(false);
        await AddColumnIfMissingAsync(conn, "NextAttempt", "DATETIME", cancellationToken).ConfigureAwait(false);

        // JSON array of the destinations that refused the payload. Null = every destination.
        await AddColumnIfMissingAsync(conn, "FailedTargets", "TEXT", cancellationToken).ConfigureAwait(false);

        // Public id. Id stays the insert order. Rows of earlier versions get one here.
        await AddColumnIfMissingAsync(conn, "ShortId", "TEXT", cancellationToken).ConfigureAwait(false);
        conn.CreateFunction("new_short_id", NewShortId);

        var index = conn.CreateCommand();
        index.CommandText = @"
            UPDATE DeadLetters SET ShortId = new_short_id() WHERE ShortId IS NULL;
            CREATE UNIQUE INDEX IF NOT EXISTS idx_short_id ON DeadLetters(ShortId);
            CREATE INDEX IF NOT EXISTS idx_next_attempt ON DeadLetters(NextAttempt)";
        await index.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        _logger.LogDebug("Dead letter database initialized");
    }

    // No look-alike characters: people read these ids aloud.
    private static string NewShortId() => RandomNumberGenerator.GetString("23456789abcdefghjkmnpqrstuvwxyz", 12);

    private static async Task AddColumnIfMissingAsync(SqliteConnection conn, string name, string definition, CancellationToken cancellationToken)
    {
        var exists = conn.CreateCommand();
        exists.CommandText = "SELECT COUNT(*) FROM pragma_table_info('DeadLetters') WHERE name = @name";
        exists.Parameters.AddWithValue("@name", name);
        if (Convert.ToInt64(await exists.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0)
            return;

        var add = conn.CreateCommand();
        add.CommandText = $"ALTER TABLE DeadLetters ADD COLUMN {name} {definition}";
        await add.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task SaveDeadLetterAsync(string environmentName, string objectName, string databaseName, JsonElement data, Exception exception, CancellationToken cancellationToken = default, IReadOnlyCollection<string>? failedTargets = null)
    {
        var dataJson = JsonSerializer.Serialize(data);
        var dataHash = PayloadHash(dataJson);

        // Kept in the original shape so existing rows and the UI's filters stay consistent
        var trackingObjectName = $"{environmentName}_{objectName}";
        var sourceKey = $"{trackingObjectName}_{databaseName}";

        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        using var tx = conn.BeginTransaction();
        try
        {
            // Check if this exact message was already saved
            var checkCommand = conn.CreateCommand();
            checkCommand.Transaction = tx;
            checkCommand.CommandText = "SELECT Id, FailedTargets FROM DeadLetters WHERE SourceKey = @sourceKey AND DataHash = @dataHash";
            checkCommand.Parameters.AddWithValue("@sourceKey", sourceKey);
            checkCommand.Parameters.AddWithValue("@dataHash", dataHash);

            long? existingId = null;
            string? existingTargets = null;
            using (var existing = await checkCommand.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await existing.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    existingId = existing.GetInt64(0);
                    existingTargets = existing.IsDBNull(1) ? null : existing.GetString(1);
                }
            }

            if (existingId is { } id)
            {
                // Merge failed targets for a repeated payload. Null on the row = every destination: no merge required.
                if (existingTargets != null && failedTargets is { Count: > 0 })
                {
                    var merge = conn.CreateCommand();
                    merge.Transaction = tx;
                    merge.CommandText = "UPDATE DeadLetters SET FailedTargets = @targets WHERE Id = @id";
                    merge.Parameters.AddWithValue("@id", id);
                    merge.Parameters.AddWithValue("@targets",
                        JsonSerializer.Serialize(ParseTargets(existingTargets)!.Union(failedTargets, StringComparer.Ordinal)));
                    await merge.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
                }

                _logger.LogDebug($"Dead letter already exists for {sourceKey} with hash {dataHash}, skipping duplicate");
                return;
            }

            // Insert new dead letter
            var insertCommand = conn.CreateCommand();
            insertCommand.Transaction = tx;
            insertCommand.CommandText = @"
                INSERT INTO DeadLetters (ShortId, SourceKey, TrackingObjectName, EnvironmentName, DatabaseName, DataHash, Data, ErrorMessage, FailedTargets)
                VALUES (@shortId, @sourceKey, @trackingObjectName, @environmentName, @databaseName, @dataHash, @data, @errorMessage, @failedTargets)
            ";
            insertCommand.Parameters.AddWithValue("@shortId", NewShortId());
            insertCommand.Parameters.AddWithValue("@sourceKey", sourceKey);
            insertCommand.Parameters.AddWithValue("@trackingObjectName", trackingObjectName);
            insertCommand.Parameters.AddWithValue("@environmentName", environmentName);
            insertCommand.Parameters.AddWithValue("@databaseName", databaseName);
            insertCommand.Parameters.AddWithValue("@dataHash", dataHash);
            insertCommand.Parameters.AddWithValue("@data", dataJson);
            insertCommand.Parameters.AddWithValue("@errorMessage", exception.Message);
            insertCommand.Parameters.AddWithValue("@failedTargets",
                failedTargets is { Count: > 0 } ? JsonSerializer.Serialize(failedTargets) : DBNull.Value);

            await insertCommand.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await tx.CommitAsync(cancellationToken).ConfigureAwait(false);
            _logger.LogWarning($"Saved dead letter for {objectName} in {environmentName} ({databaseName}): {exception.Message}");
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }

    public async Task PurgeOldDeadLettersAsync(CancellationToken cancellationToken = default)
    {
        var cutoffDate = DateTime.UtcNow.AddDays(-_retentionDays);

        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        var command = conn.CreateCommand();
        command.CommandText = "DELETE FROM DeadLetters WHERE Timestamp < @cutoffDate";
        command.Parameters.AddWithValue("@cutoffDate", cutoffDate);

        var deletedCount = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (deletedCount > 0)
        {
            _logger.LogInformation($"Purged {deletedCount} dead letters older than {_retentionDays} days");
        }
    }

    private const long MinReclaimableBytes = 10 * 1024 * 1024;

    private const int CompactionIntervalDays = 7;

    /// <summary>Returns unused space to the disk, at most once every seven days. Skipped while dead letters arrive: compacting locks the file.</summary>
    public async Task<bool> CompactIfQuietAsync(CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var check = conn.CreateCommand();
        check.CommandText = @"
            SELECT f.freelist_count * s.page_size
            FROM pragma_freelist_count f, pragma_page_size s, pragma_page_count p, pragma_user_version v
            WHERE f.freelist_count * s.page_size >= @minimum
              AND f.freelist_count * 4 >= p.page_count
              AND v.user_version <= @today - @interval
              AND NOT EXISTS (SELECT 1 FROM DeadLetters WHERE Timestamp >= datetime('now', '-1 hour'))
        ";
        var today = DateTime.UtcNow.Subtract(DateTime.UnixEpoch).Days;
        check.Parameters.AddWithValue("@minimum", MinReclaimableBytes);
        check.Parameters.AddWithValue("@today", today);
        check.Parameters.AddWithValue("@interval", CompactionIntervalDays);
        if (await check.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not long reclaimable)
            return false;

        var vacuum = conn.CreateCommand();
        // user_version stores the day of the last attempt.
        vacuum.CommandText = $"PRAGMA user_version = {today}; VACUUM";
        await vacuum.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Compacted the dead letter store: {Megabytes} MB returned to the disk", reclaimable / 1024 / 1024);
        return true;
    }

    /// <summary>Everything replay needs. Null EnvironmentName means the row predates the column.</summary>
    public sealed record DeadLetterRecord(string Id, string? EnvironmentName, string ObjectName, string DatabaseName, string Data, int Attempts,
        IReadOnlyList<string>? FailedTargets = null);

    /// <summary>Null (replay everywhere) for a missing or unreadable value: resending is safer than dropping.</summary>
    internal static List<string>? ParseTargets(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<string>>(json); }
        catch (JsonException) { return null; }
    }

    public async Task<DeadLetterRecord?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = "SELECT ShortId, EnvironmentName, TrackingObjectName, DatabaseName, Data, Attempts, FailedTargets FROM DeadLetters WHERE ShortId = @id";
        command.Parameters.AddWithValue("@id", id);

        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            return null;

        return ReadRecord(reader);
    }

    /// <summary>Expects the column order of the SELECT in <see cref="GetAsync"/>.</summary>
    private static DeadLetterRecord ReadRecord(SqliteDataReader reader)
    {
        var environmentName = reader.IsDBNull(1) ? null : reader.GetString(1);
        var trackingObjectName = reader.GetString(2);

        // TrackingObjectName is "{environment}_{object}". The environment name makes the split unambiguous for names with underscores.
        var objectName = environmentName != null && trackingObjectName.StartsWith(environmentName + "_", StringComparison.Ordinal)
            ? trackingObjectName[(environmentName.Length + 1)..]
            : trackingObjectName;

        return new DeadLetterRecord(reader.GetString(0), environmentName, objectName, reader.GetString(3), reader.GetString(4), reader.GetInt32(5),
            ParseTargets(reader.IsDBNull(6) ? null : reader.GetString(6)));
    }

    /// <summary>Returns each environment and destination set that has rows due for replay.</summary>
    public async Task<IReadOnlyList<(string Environment, string? FailedTargets)>> GetDueGroupsAsync(int maxAttempts, CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = @"
            SELECT DISTINCT EnvironmentName, FailedTargets
            FROM DeadLetters
            WHERE Attempts < @maxAttempts
              AND (NextAttempt IS NULL OR NextAttempt <= @now)
              AND EnvironmentName IS NOT NULL
        ";
        command.Parameters.AddWithValue("@maxAttempts", maxAttempts);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);

        var groups = new List<(string, string?)>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            groups.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));

        return groups;
    }

    /// <summary>
    /// Returns rows with elapsed backoff and remaining attempts, oldest first. Rows at <paramref name="maxAttempts"/> are excluded and require a manual replay or discard.
    /// </summary>
    public async Task<IReadOnlyList<DeadLetterRecord>> GetDueForReplayAsync(
        int maxAttempts, int limit, CancellationToken cancellationToken = default, (string Environment, string? FailedTargets)? group = null)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = @"
            SELECT ShortId, EnvironmentName, TrackingObjectName, DatabaseName, Data, Attempts, FailedTargets
            FROM DeadLetters
            WHERE Attempts < @maxAttempts
              AND (NextAttempt IS NULL OR NextAttempt <= @now)
              AND EnvironmentName IS NOT NULL
              AND (@environment IS NULL OR (EnvironmentName = @environment AND FailedTargets IS @targets))
            ORDER BY Timestamp
            LIMIT @limit
        ";
        command.Parameters.AddWithValue("@environment", (object?)group?.Environment ?? DBNull.Value);
        command.Parameters.AddWithValue("@targets", (object?)group?.FailedTargets ?? DBNull.Value);
        command.Parameters.AddWithValue("@maxAttempts", maxAttempts);
        command.Parameters.AddWithValue("@now", DateTime.UtcNow);
        command.Parameters.AddWithValue("@limit", limit);

        var records = new List<DeadLetterRecord>();
        using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            records.Add(ReadRecord(reader));

        return records;
    }

    /// <summary>Records a failed replay: one more attempt, a later due time, and the newest error.</summary>
    public async Task RecordReplayFailureAsync(string id, string error, DateTime nextAttempt, CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = @"
            UPDATE DeadLetters
            SET Attempts = Attempts + 1, NextAttempt = @nextAttempt, ErrorMessage = @error
            WHERE ShortId = @id
        ";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@error", error);
        command.Parameters.AddWithValue("@nextAttempt", nextAttempt);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Narrows a row to the destinations still refusing it, so a retry leaves the healthy ones alone.</summary>
    public async Task SetFailedTargetsAsync(string id, IEnumerable<string> targets, CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = "UPDATE DeadLetters SET FailedTargets = @targets WHERE ShortId = @id";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@targets", JsonSerializer.Serialize(targets));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Postpones a row without spending an attempt, for a replay that was never tried.</summary>
    public async Task DeferAsync(string id, DateTime nextAttempt, CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = "UPDATE DeadLetters SET NextAttempt = @nextAttempt WHERE ShortId = @id";
        command.Parameters.AddWithValue("@id", id);
        command.Parameters.AddWithValue("@nextAttempt", nextAttempt);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Puts a row back in the automatic rotation, used when a manual replay fails.</summary>
    public async Task ResetAttemptsAsync(string id, CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = "UPDATE DeadLetters SET Attempts = 0, NextAttempt = NULL WHERE ShortId = @id";
        command.Parameters.AddWithValue("@id", id);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = "DELETE FROM DeadLetters WHERE ShortId = @id";
        command.Parameters.AddWithValue("@id", id);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <summary>Adds the filter parameters to <paramref name="command"/> and returns the WHERE clause. The list and the purge share it.</summary>
    internal static string AddFilter(SqliteCommand command, string? search, string? objectFilter)
    {
        var conditions = new List<string>();
        if (!string.IsNullOrEmpty(search))
        {
            conditions.Add(@"(TrackingObjectName LIKE @search ESCAPE '\' OR ErrorMessage LIKE @search ESCAPE '\' OR DatabaseName LIKE @search ESCAPE '\')");
            var literal = search.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
            command.Parameters.AddWithValue("@search", $"%{literal}%");
        }
        if (!string.IsNullOrEmpty(objectFilter))
        {
            conditions.Add("TrackingObjectName = @objectFilter");
            command.Parameters.AddWithValue("@objectFilter", objectFilter);
        }

        return conditions.Count > 0 ? " WHERE " + string.Join(" AND ", conditions) : "";
    }

    /// <summary>Deletes every row matching the same filters the list view uses.</summary>
    public async Task<int> PurgeAsync(string? search, string? objectFilter, CancellationToken cancellationToken = default)
    {
        using var conn = new SqliteConnection(_sinkholeConnectionString);
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

        var command = conn.CreateCommand();
        command.CommandText = "DELETE FROM DeadLetters" + AddFilter(command, search, objectFilter);

        var deleted = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        _logger.LogWarning("Purged {Count} dead letter(s) from the web UI", deleted);
        return deleted;
    }

    /// <summary>Identifies a payload: the dead letter dedupe key, and the base of the <c>X-Trignis-Delivery</c> header.</summary>
    public static string PayloadHash(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
}