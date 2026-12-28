using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Trignis.Models;
using Trignis.Services;
using Xunit;

namespace Trignis.Tests.Stress;

[Collection("SqliteTests")]
public sealed class DeadLetterDrainTests
{
    [Fact]
    public async Task FailingDestination_StopsAfterThreeRows_AndHealthyDestinationDrainsFully()
    {
        await using var down = new HttpSink { Status = 500 };
        await using var up = new HttpSink();
        await using var host = await StartAsync(("down", down.Url), ("up", up.Url));
        foreach (var id in Enumerable.Range(1, 30)) await SaveAsync(host, "down", id);
        foreach (var id in Enumerable.Range(1, 60)) await SaveAsync(host, "up", id);

        var service = new DeadLetterReplayService(NullLogger<DeadLetterReplayService>.Instance, host.DeadLetters, host.Replayer, Options.Create(new GlobalSettings()));
        await service.ReplayDueAsync(5, CancellationToken.None);

        Assert.Equal(Enumerable.Range(1, 60).Select(i => (long)i), up.Accepted);
        Assert.Equal(DeadLetterReplayService.MaxConsecutiveFailures, down.Requests);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    public async Task RedirectThatDropsThePayload_IsAFailure(int status)
    {
        await using var target = new HttpSink();
        await using var moved = new HttpSink { Status = status, RedirectTo = target.Url };
        await using var host = await StartAsync(("moved", moved.Url));
        await SaveAsync(host, "moved", 1);

        var result = await host.Replayer.ReplayAsync((await host.DeadLetters.GetDueForReplayAsync(5, 1))[0], CancellationToken.None);

        Assert.Equal(DeadLetterReplayer.Outcome.Failed, result.Outcome);
        Assert.Contains("redirected", result.Reason);
        Assert.Equal(1, target.Requests);
    }

    private static Task SaveAsync(StressHost host, string environment, int id) =>
        host.DeadLetters.SaveDeadLetterAsync(environment, "items", "src", JsonSerializer.SerializeToElement(new[] { new { id } }), new Exception("down"));

    private static async Task<StressHost> StartAsync(params (string Name, string Url)[] environments)
    {
        var host = new StressHost();
        foreach (var (name, url) in environments)
            host.WriteEnvJson(name, $$"""
                {
                  "Provider": "mssql",
                  "ConnectionStrings": { "src": "Server=127.0.0.1,1;Connect Timeout=1" },
                  "ChangeTracking": {
                    "PollingIntervalSeconds": 3600,
                    "ExportToFile": false,
                    "ExportToApi": true,
                    "RetryCount": 0,
                    "TrackingObjects": [{ "Name": "items", "Database": "src", "TableName": "dbo.Items", "StoredProcedureName": "web.get_items", "InitialSyncMode": "Full" }],
                    "ApiEndpoints": [{ "Key": "sink", "Url": "{{url}}" }]
                  }
                }
                """);
        await host.StartAsync();
        return host;
    }
}
