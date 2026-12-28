using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Trignis.Helpers;
using Trignis.Models;
using Trignis.Services;

namespace Trignis.Tests.Stress;

// Runs ChangeTrackingBackgroundService over a throwaway working directory
internal sealed class StressHost : IAsyncDisposable
{
    private readonly string _originalCwd;
    private readonly IOptions<GlobalSettings> _settings;
    private readonly CancellationTokenSource _stop = new();
    private Task? _execute;

    public string Root { get; }
    public string EnvDir { get; }
    public EnvironmentConfigService ConfigService { get; }
    public ChangeTrackingBackgroundService Service { get; }
    public DeadLetterService DeadLetters { get; }
    public DeadLetterReplayer Replayer { get; }
    public PauseService Pauses { get; }
    public string StateDb => Path.Combine(Root, "state.db");

    // Set TRIGNIS_STRESS_LOG to a file path to capture service logs while debugging a stress run
    private static readonly string? LogPath = Environment.GetEnvironmentVariable("TRIGNIS_STRESS_LOG");

    private static ILogger<T> Log<T>() =>
        LogPath is null ? NullLogger<T>.Instance : new FileLogger<T>(LogPath);

    public StressHost(int pollingIntervalSeconds = 1, ILogger<ChangeTrackingBackgroundService>? serviceLog = null)
    {
        // The encrypted JSON provider reads from AppContext.BaseDirectory: environment files outside it are skipped as optional.
        _originalCwd = Environment.CurrentDirectory;
        Root = Path.Combine(AppContext.BaseDirectory, $"stress-{Guid.NewGuid():N}");
        EnvDir = Path.Combine(Root, "environments");
        Directory.CreateDirectory(EnvDir);
        Environment.CurrentDirectory = AppContext.BaseDirectory;

        // DeadLetterService uses the relative path sinkhole.db in this directory. Dead letters must not persist between tests.
        SqliteConnection.ClearAllPools();
        File.Delete(Path.Combine(AppContext.BaseDirectory, "sinkhole.db"));

        var settings = _settings = Options.Create(new GlobalSettings
        {
            PollingIntervalSeconds = pollingIntervalSeconds,
            RetryCount = 1,
            RetryDelaySeconds = 1
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ChangeTracking:StateDbPath"] = Path.Combine(Root, "state.db")
            })
            .Build();

        var encryption = new EncryptionService(Root);
        ConfigService = new EnvironmentConfigService(Log<EnvironmentConfigService>(), encryption);

        var retries = new RetryPolicies(Log<RetryPolicies>(), settings);
        var deadLetters = DeadLetters = new DeadLetterService(Log<DeadLetterService>(), settings);
        var exports = new ExportService(
            Log<ExportService>(),
            new StubHttpClientFactory(),
            new MessageQueueService(Log<MessageQueueService>()),
            new OAuth2TokenService(Log<OAuth2TokenService>(), new StubHttpClientFactory()),
            retries,
            settings);

        Service = new ChangeTrackingBackgroundService(
            serviceLog ?? Log<ChangeTrackingBackgroundService>(),
            config,
            settings,
            new StubLifetime(),
            deadLetters,
            exports,
            retries,
            ConfigService,
            Pauses = new PauseService(config));

        Replayer = new DeadLetterReplayer(deadLetters, exports, ConfigService, Pauses);
    }

    // Tests describe environments in JSON; the converter writes the YAML file the service reads.
    public void WriteEnvJson(string name, string json) => File.WriteAllText(EnvFile(name), EnvironmentMigration.FromJson(json, _settings.Value));

    public async Task StartAsync()
    {
        var loaded = Directory.GetFiles(EnvDir, "*.yaml")
            .Select(ConfigService.LoadFile)
            .Where(x => x is not null)
            .Select(x => x!)
            .ToList();

        ConfigService.Initialize(loaded, EnvDir);
        ConfigService.StartWatching();

        await Service.StartAsync(_stop.Token);
        _execute = Service.ExecuteTask;
    }

    // Snapshots the private lifecycle dictionary under the service's own gate so a reload in flight is never observed half-applied
    public async Task<IReadOnlyDictionary<string, Task>> LiveTasksAsync()
    {
        var gate = (SemaphoreSlim)Field("_lifecycleGate").GetValue(Service)!;
        await gate.WaitAsync();
        try
        {
            var raw = (IDictionary)Field("_envTasks").GetValue(Service)!;
            var result = new Dictionary<string, Task>();
            foreach (DictionaryEntry entry in raw)
                result[(string)entry.Key] = (Task)entry.Value!.GetType().GetProperty("Task")!.GetValue(entry.Value)!;
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private static FieldInfo Field(string name) =>
        typeof(ChangeTrackingBackgroundService).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;

    // Raises the hot-reload event the watcher would raise, without waiting on the 500ms debounce
    public void RaiseConfigurationChanged(EnvironmentChangeEvent e)
    {
        var field = typeof(EnvironmentConfigService)
            .GetField("ConfigurationChanged", BindingFlags.NonPublic | BindingFlags.Instance)!;

        ((Action<EnvironmentChangeEvent>?)field.GetValue(ConfigService))?.Invoke(e);
    }

    public EnvironmentConfig Config(string name) =>
        ConfigService.Environments.First(x => x.Name == name);

    public string EnvFile(string name) => Path.Combine(EnvDir, $"{name}.yaml");

    public void WriteEnv(string name, string connectionString, string? storedProcedure, int pollingIntervalSeconds = 1)
    {
        var objects = storedProcedure is null
            ? "[]"
            : $$"""
                [{
                    "Name": "{{name}}_obj",
                    "Database": "probe",
                    "TableName": "dbo.Probe",
                    "StoredProcedureName": "{{storedProcedure}}",
                    "InitialSyncMode": "Full"
                  }]
                """;

        var json = $$"""
            {
              "Provider": "mssql",
              "ConnectionStrings": { "probe": "{{connectionString.Replace("\\", "\\\\")}}" },
              "ChangeTracking": {
                "PollingIntervalSeconds": {{pollingIntervalSeconds}},
                "ExportToFile": false,
                "ExportToApi": false,
                "TrackingObjects": {{objects}},
                "ApiEndpoints": []
              }
            }
            """;

        File.WriteAllText(EnvFile(name), EnvironmentMigration.FromJson(json, _settings.Value));
    }

    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        if (_execute is not null) await _execute.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();

        ConfigService.Dispose();
        Service.Dispose();
        _stop.Dispose();

        Environment.CurrentDirectory = _originalCwd;
        SqliteConnection.ClearAllPools();
        Directory.Delete(Root, recursive: true);
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }
}
