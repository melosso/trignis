using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Trignis.Models;
using Trignis.Services;
using Xunit;

namespace Trignis.Tests.Services;

/// <summary>
/// Tests for DeadLetterService: schema initialisation, record persistence, deduplication and purge. Each test sets Environment.CurrentDirectory to a unique temp directory in InitializeAsync (DeadLetterService uses the relative path sinkhole.db) and calls SqliteConnection.ClearAllPools() in DisposeAsync.
/// </summary>
[Collection("SqliteTests")]
public sealed class DeadLetterServiceTests : IAsyncLifetime
{
    private readonly string _tempDir =
        Path.Combine(Path.GetTempPath(), $"trignis-dlq-{Guid.NewGuid():N}");

    private string? _savedWorkingDir;
    private DeadLetterService _svc = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_tempDir);
        _savedWorkingDir = Environment.CurrentDirectory;
        Environment.CurrentDirectory = _tempDir;

        _svc = new DeadLetterService(NullLogger<DeadLetterService>.Instance, Options.Create(new GlobalSettings()));
        await _svc.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools(); // release pooled handles before deleting the file
        if (_savedWorkingDir != null)
            Environment.CurrentDirectory = _savedWorkingDir;
        Directory.Delete(_tempDir, recursive: true);
        return Task.CompletedTask;
    }

    // Schema initialisation
    [Fact]
    public async Task InitializeAsync_CreatesDeadLettersTable()
    {
        await using var conn = Open();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='DeadLetters'";
        var count = (long)(await cmd.ExecuteScalarAsync())!;
        Assert.Equal(1L, count);
    }

    [Fact]
    public async Task InitializeAsync_IsIdempotent_WhenCalledTwice()
    {
        await _svc.InitializeAsync(); // must not throw on existing schema
    }

    // SaveDeadLetterAsync
    [Fact]
    public async Task SaveDeadLetter_InsertsRecord()
    {
        var data = JsonDocument.Parse(@"{""id"":1,""name"":""Test""}").RootElement;

        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new InvalidOperationException("downstream timeout"));

        Assert.Equal(1L, await CountRowsAsync());
    }

    [Fact]
    public async Task SaveDeadLetter_StoresCorrectFields()
    {
        var data = JsonDocument.Parse(@"{""orderId"":42}").RootElement;

        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("connection refused"));

        await using var conn = Open();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT TrackingObjectName, EnvironmentName, DatabaseName, ErrorMessage FROM DeadLetters LIMIT 1";
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        // TrackingObjectName has the format "{environment}_{object}". The environment is also stored in its own column for replay.
        Assert.Equal("TestEnv_Orders", reader.GetString(0));
        Assert.Equal("TestEnv", reader.GetString(1));
        Assert.Equal("SalesDB", reader.GetString(2));
        Assert.Equal("connection refused", reader.GetString(3));
    }

    [Fact]
    public async Task GetAsync_SplitsObjectNameBackOut_WhenNamesContainUnderscores()
    {
        var data = JsonDocument.Parse(@"{""orderId"":42}").RootElement;
        await _svc.SaveDeadLetterAsync("prod_eu", "sales_orders", "SalesDB", data, new Exception("boom"));

        await using var conn = Open();
        await conn.OpenAsync();
        var idCmd = conn.CreateCommand();
        idCmd.CommandText = "SELECT ShortId FROM DeadLetters LIMIT 1";
        var id = (string)(await idCmd.ExecuteScalarAsync())!;

        var record = await _svc.GetAsync(id);

        Assert.NotNull(record);
        Assert.Equal("prod_eu", record!.EnvironmentName);
        Assert.Equal("sales_orders", record.ObjectName);
    }

    [Fact]
    public async Task InitializeAsync_GivesRowsOfEarlierVersionsAnId_AndKeepsItOnRestart()
    {
        for (var i = 0; i < 3; i++)
            await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", JsonDocument.Parse($"[{i}]").RootElement, new Exception("err"));
        await using (var conn = Open())
        {
            await conn.OpenAsync();
            var old = conn.CreateCommand();
            old.CommandText = "DROP INDEX idx_short_id; ALTER TABLE DeadLetters DROP COLUMN ShortId;";
            await old.ExecuteNonQueryAsync();
        }

        await _svc.InitializeAsync();
        var ids = (await _svc.GetDueForReplayAsync(5, 10)).Select(r => r.Id).ToList();
        await _svc.InitializeAsync();

        Assert.Equal(3, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Matches("^[2-9a-z]{12}$", id));
        Assert.Equal(ids, (await _svc.GetDueForReplayAsync(5, 10)).Select(r => r.Id));
    }

    [Fact]
    public async Task DeleteAsync_RemovesOnlyThatRow()
    {
        var ex = new Exception("err");
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", JsonDocument.Parse(@"{""id"":1}").RootElement, ex);
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", JsonDocument.Parse(@"{""id"":2}").RootElement, ex);

        await using var conn = Open();
        await conn.OpenAsync();
        var idCmd = conn.CreateCommand();
        idCmd.CommandText = "SELECT ShortId FROM DeadLetters ORDER BY Id LIMIT 1";
        var id = (string)(await idCmd.ExecuteScalarAsync())!;

        Assert.True(await _svc.DeleteAsync(id));
        Assert.False(await _svc.DeleteAsync(id)); // already gone
        Assert.Equal(1L, await CountRowsAsync());
    }

    [Fact]
    public async Task PurgeAsync_HonoursTheObjectFilter()
    {
        var ex = new Exception("err");
        var data = JsonDocument.Parse(@"{""id"":1}").RootElement;
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, ex);
        await _svc.SaveDeadLetterAsync("TestEnv", "Customers", "SalesDB", data, ex);

        var deleted = await _svc.PurgeAsync(search: null, objectFilter: "TestEnv_Orders");

        Assert.Equal(1, deleted);
        Assert.Equal(1L, await CountRowsAsync()); // Customers survives
    }

    [Theory]
    [InlineData("%")]
    [InlineData("_rders")]
    [InlineData(@"\")]
    public async Task PurgeAsync_TreatsWildcardsInTheSearchAsText(string search)
    {
        var data = JsonDocument.Parse(@"{""id"":1}").RootElement;
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("err"));

        Assert.Equal(0, await _svc.PurgeAsync(search, objectFilter: null));
        Assert.Equal(1L, await CountRowsAsync());
    }

    [Fact]
    public async Task SaveDeadLetter_SkipsDuplicate_SameTrackingObjectAndData()
    {
        var data = JsonDocument.Parse(@"{""id"":99}").RootElement;
        var ex = new Exception("fail");

        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, ex);
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, ex); // exact duplicate

        Assert.Equal(1L, await CountRowsAsync()); // only one row written
    }

    [Fact]
    public async Task SaveDeadLetter_InsertsBoth_WhenDataDiffers()
    {
        var data1 = JsonDocument.Parse(@"{""id"":1}").RootElement;
        var data2 = JsonDocument.Parse(@"{""id"":2}").RootElement;
        var ex = new Exception("fail");

        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data1, ex);
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data2, ex);

        Assert.Equal(2L, await CountRowsAsync());
    }

    [Fact]
    public async Task SaveDeadLetter_InsertsBoth_WhenTrackingObjectDiffers()
    {
        var data = JsonDocument.Parse(@"{""id"":1}").RootElement;
        var ex = new Exception("fail");

        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, ex);
        await _svc.SaveDeadLetterAsync("TestEnv", "Customers", "SalesDB", data, ex);

        Assert.Equal(2L, await CountRowsAsync());
    }

    [Fact]
    public async Task CompactIfQuiet_ShrinksTheFile_OnlyWithoutRecentDeadLetters()
    {
        var large = JsonSerializer.SerializeToElement(new string('x', 12 * 1024 * 1024));
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", large, new Exception("err"));
        await _svc.PurgeAsync(search: null, objectFilter: null);
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", JsonSerializer.SerializeToElement(1), new Exception("err"));

        Assert.False(await _svc.CompactIfQuietAsync());

        await using (var conn = new SqliteConnection("Data Source=sinkhole.db"))
        {
            await conn.OpenAsync();
            var age = conn.CreateCommand();
            age.CommandText = "UPDATE DeadLetters SET Timestamp = datetime('now', '-2 hours')";
            await age.ExecuteNonQueryAsync();
        }

        Assert.True(await _svc.CompactIfQuietAsync());
        Assert.InRange(new FileInfo("sinkhole.db").Length, 1, 1024 * 1024);
        Assert.Equal(1L, await CountRowsAsync());

        // The second round qualifies again, except for the seven-day limit.
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", large, new Exception("err"));
        await _svc.PurgeAsync(search: null, objectFilter: null);
        Assert.False(await _svc.CompactIfQuietAsync());

        await using (var conn = new SqliteConnection("Data Source=sinkhole.db"))
        {
            await conn.OpenAsync();
            var week = conn.CreateCommand();
            week.CommandText = $"PRAGMA user_version = {DateTime.UtcNow.Subtract(DateTime.UnixEpoch).Days - 7}";
            await week.ExecuteNonQueryAsync();
        }

        Assert.True(await _svc.CompactIfQuietAsync());
    }

    // PurgeOldDeadLettersAsync
    [Fact]
    public async Task PurgeOldDeadLetters_RemovesRecordsOlderThanRetention()
    {
        await InsertOldRecordAsync("old_SalesDB", "old", "SalesDB", "hash-old", 90);

        await _svc.PurgeOldDeadLettersAsync();

        Assert.Equal(0L, await CountRowsAsync());
    }

    [Fact]
    public async Task PurgeOldDeadLetters_PreservesRecentRecords()
    {
        var data = JsonDocument.Parse(@"{""id"":1}").RootElement;
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("err"));

        await _svc.PurgeOldDeadLettersAsync();

        Assert.Equal(1L, await CountRowsAsync());
    }

    [Fact]
    public async Task PurgeOldDeadLetters_OnlyRemovesOldRecords_WhenMixed()
    {
        var data = JsonDocument.Parse(@"{""id"":1}").RootElement;
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("err"));
        await InsertOldRecordAsync("stale_SalesDB", "stale", "SalesDB", "hash-stale", 100);

        Assert.Equal(2L, await CountRowsAsync());

        await _svc.PurgeOldDeadLettersAsync();

        Assert.Equal(1L, await CountRowsAsync()); // recent record survives
    }

    // Helpers
    /// Opens a non-pooled connection to the current test's sinkhole.db.
    private static SqliteConnection Open() =>
        new("Data Source=sinkhole.db;Pooling=False");

    private static async Task<long> CountRowsAsync()
    {
        await using var conn = Open();
        await conn.OpenAsync();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM DeadLetters";
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task InsertOldRecordAsync(
        string sourceKey, string trackingName, string dbName, string hash, int daysAgo)
    {
        await using var conn = Open();
        await conn.OpenAsync();
        var insert = conn.CreateCommand();
        insert.CommandText = $@"
            INSERT INTO DeadLetters (SourceKey, TrackingObjectName, DatabaseName, DataHash, Data, ErrorMessage, Timestamp)
            VALUES (@sk, @tn, @dn, @h, '{{}}', 'err', datetime('now', '-{daysAgo} days'))";
        insert.Parameters.AddWithValue("@sk", sourceKey);
        insert.Parameters.AddWithValue("@tn", trackingName);
        insert.Parameters.AddWithValue("@dn", dbName);
        insert.Parameters.AddWithValue("@h", hash);
        await insert.ExecuteNonQueryAsync();
    }

    // Failed destinations
    [Fact]
    public async Task SaveDeadLetterAsync_RemembersWhichDestinationsFailed_AndMergesARepeat()
    {
        var data = JsonDocument.Parse(@"[{""id"":1}]").RootElement;

        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("a down"), failedTargets: ["HTTP:a"]);
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("b down"), failedTargets: ["HTTP:b", "HTTP:a"]);

        var record = Assert.Single(await _svc.GetDueForReplayAsync(5, 10));
        Assert.Equal(["HTTP:a", "HTTP:b"], record.FailedTargets);
    }

    [Fact]
    public async Task SaveDeadLetterAsync_WithoutTargets_MeansEveryDestination()
    {
        var data = JsonDocument.Parse(@"[{""id"":1}]").RootElement;

        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("err"));
        // A later narrower failure must not shrink "everything" down to one destination
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("err"), failedTargets: ["HTTP:a"]);

        Assert.Null(Assert.Single(await _svc.GetDueForReplayAsync(5, 10)).FailedTargets);
    }

    [Fact]
    public async Task DeferAsync_PostponesWithoutSpendingAnAttempt()
    {
        var data = JsonDocument.Parse(@"[{""id"":1}]").RootElement;
        await _svc.SaveDeadLetterAsync("TestEnv", "Orders", "SalesDB", data, new Exception("err"));
        var record = Assert.Single(await _svc.GetDueForReplayAsync(5, 10));

        await _svc.DeferAsync(record.Id, DateTime.UtcNow.AddMinutes(5));

        Assert.Empty(await _svc.GetDueForReplayAsync(5, 10));
        Assert.Equal(0, (await _svc.GetAsync(record.Id))!.Attempts);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    public void ParseTargets_FallsBackToEveryDestination_OnMissingOrBrokenValue(string? stored) =>
        Assert.Null(DeadLetterService.ParseTargets(stored));
}
