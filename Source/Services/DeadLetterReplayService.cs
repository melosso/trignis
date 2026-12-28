using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Trignis.Models;

namespace Trignis.Services;

/// <summary>
/// Retries dead letters with exponential backoff until success or the attempt limit. Separate from <see cref="DeadLetterQueueMonitor"/>: disabling alerting does not disable retries.
/// </summary>
public sealed class DeadLetterReplayService : BackgroundService
{
    /// <summary>Long enough that a destination down overnight is still retried a few times.</summary>
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(6);

    /// <summary>Rows held in memory per destination.</summary>
    private const int BatchSize = 25;

    /// <summary>Consecutive failures before a destination waits for the next pass.</summary>
    internal const int MaxConsecutiveFailures = 3;

    private const int MaxParallelDestinations = 8;

    /// <summary>How soon a row held by a pause is looked at again.</summary>
    private static readonly TimeSpan PausedRecheck = TimeSpan.FromMinutes(5);

    /// <summary>How soon an unroutable row is looked at again.</summary>
    internal static readonly TimeSpan UnroutableRecheck = TimeSpan.FromHours(1);

    private readonly ILogger<DeadLetterReplayService> _logger;
    private readonly DeadLetterService _deadLetters;
    private readonly DeadLetterReplayer _replayer;
    private readonly GlobalSettings _settings;

    public DeadLetterReplayService(
        ILogger<DeadLetterReplayService> logger,
        DeadLetterService deadLetters,
        DeadLetterReplayer replayer,
        IOptions<GlobalSettings> settings)
    {
        _logger = logger;
        _deadLetters = deadLetters;
        _replayer = replayer;
        _settings = settings.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var maxAttempts = _settings.DeadLetterMaxReplayAttempts;

        if (!_settings.DeadLetterAutoReplayEnabled || maxAttempts <= 0)
        {
            _logger.LogDebug("Automatic dead letter replay is disabled");
            return;
        }

        var interval = TimeSpan.FromSeconds(Math.Max(5, _settings.DeadLetterReplayIntervalSeconds));
        _logger.LogDebug("Automatic dead letter replay started (Interval: {Interval}s, Max attempts: {Max})",
            interval.TotalSeconds, maxAttempts);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken);
                await ReplayDueAsync(maxAttempts, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                _logger.LogDebug("Automatic dead letter replay cancelled");
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during automatic dead letter replay");
            }
        }
    }

    internal async Task ReplayDueAsync(int maxAttempts, CancellationToken ct)
    {
        // One hanging destination must not hold up the others.
        await Parallel.ForEachAsync(
            await _deadLetters.GetDueGroupsAsync(maxAttempts, ct),
            new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDestinations, CancellationToken = ct },
            async (group, token) =>
            {
                while (await ReplayBatchAsync(group, maxAttempts, token)) { }
            });
    }

    /// <summary>Returns true if more rows are due and the destination accepts them.</summary>
    private async Task<bool> ReplayBatchAsync((string Environment, string? FailedTargets) group, int maxAttempts, CancellationToken ct)
    {
        var due = await _deadLetters.GetDueForReplayAsync(maxAttempts, BatchSize, ct, group);
        var replayed = 0;
        var consecutiveFailures = 0;

        foreach (var record in due)
        {
            ct.ThrowIfCancellationRequested();

            DeadLetterReplayer.Result result;
            try
            {
                result = await _replayer.ReplayAsync(record, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // An unexpected failure counts as an attempt: a payload that throws before delivery must reach the attempt limit.
                result = new DeadLetterReplayer.Result(DeadLetterReplayer.Outcome.Failed, ex.Message, []);
            }

            switch (result.Outcome)
            {
                case DeadLetterReplayer.Outcome.Replayed:
                    replayed++;
                    consecutiveFailures = 0;
                    break;

                case DeadLetterReplayer.Outcome.Unroutable:
                    // Not an attempt: a restored config makes it routable.
                    await _deadLetters.DeferAsync(record.Id, DateTime.UtcNow + UnroutableRecheck, ct);
                    _logger.LogWarning("Dead letter {Id} cannot be replayed automatically: {Reason}", record.Id, result.Reason);
                    break;

                case DeadLetterReplayer.Outcome.InProgress:
                    break;

                case DeadLetterReplayer.Outcome.Paused:
                    // Not an attempt. Defer the row: paused rows must not fill each batch.
                    await _deadLetters.DeferAsync(record.Id, DateTime.UtcNow + PausedRecheck, ct);
                    break;

                default:
                    var backoff = Backoff(record.Attempts, _settings.DeadLetterReplayBackoffSeconds);
                    await _deadLetters.RecordReplayFailureAsync(
                        record.Id, result.Reason ?? "Replay failed", DateTime.UtcNow + backoff, ct);
                    _logger.LogDebug("Dead letter {Id} failed attempt {Attempt}/{Max}, retrying in {Backoff}",
                        record.Id, record.Attempts + 1, maxAttempts, backoff);
                    consecutiveFailures++;
                    break;
            }

            if (consecutiveFailures == MaxConsecutiveFailures)
                break;
        }

        if (replayed > 0)
            _logger.LogInformation("[{Env}] Automatically replayed {Replayed} dead letter(s)", group.Environment, replayed);

        return replayed > 0 && due.Count == BatchSize && consecutiveFailures < MaxConsecutiveFailures;
    }

    /// <summary>
    /// Doubling delay, capped. <paramref name="attempts"/> is the count before this failure: attempt 0 waits one base delay, attempt 4 waits sixteen.
    /// </summary>
    internal static TimeSpan Backoff(int attempts, int baseSeconds)
    {
        var seconds = Math.Max(1, baseSeconds) * Math.Pow(2, Math.Max(0, attempts));
        return seconds >= MaxBackoff.TotalSeconds ? MaxBackoff : TimeSpan.FromSeconds(seconds);
    }
}
