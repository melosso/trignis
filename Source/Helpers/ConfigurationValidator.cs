using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Serilog;
using Trignis.Data;
using Trignis.Models;

namespace Trignis.Helpers;

/// <summary>
/// Validates configuration to catch issues early at startup
/// </summary>
public static class ConfigurationValidator
{
    /// <summary>Binds from configuration and validates. Kept for callers that only hold an IConfiguration.</summary>
    public static void ValidateConfiguration(IConfiguration configuration) =>
        ValidateConfiguration(
            configuration.GetSection("ChangeTracking:Environments").Get<EnvironmentConfig[]>() ?? [],
            configuration.GetSection("ChangeTracking:GlobalSettings").Get<GlobalSettings>() ?? new GlobalSettings(),
            configuration.GetValue<bool>("Health:Enabled", false)
                ? configuration.GetValue<int>("Health:Port", 2455)
                : null);

    /// <param name="healthPort">Null when the health endpoint is disabled.</param>
    public static void ValidateConfiguration(IReadOnlyList<EnvironmentConfig> environments, GlobalSettings globalSettings, int? healthPort)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        Log.Debug("Validating configuration...");

        ValidateGlobalSettings(globalSettings, warnings);

        if (environments.Count == 0)
        {
            errors.Add("No environments configured. Add a .yaml file to the environments folder");
        }
        else
        {
            foreach (var env in environments)
            {
                ValidateEnvironment(env, globalSettings, errors, warnings);
            }
        }

        if (healthPort is < 1 or > 65535)
        {
            errors.Add($"Health:Port is set to {healthPort} which is invalid. Valid range: 1-65535");
        }

        // Report results
        if (errors.Any())
        {
            Log.Error("Configuration validation failed with {ErrorCount} error(s):", errors.Count);
            foreach (var error in errors)
            {
                Log.Error("  – {Error}", error);
            }
            throw new InvalidOperationException($"Configuration validation failed with {errors.Count} error(s). See logs for details.");
        }

        if (warnings.Any())
        {
            Log.Warning("Configuration validation completed with {WarningCount} warning(s):", warnings.Count);
            foreach (var warning in warnings)
            {
                Log.Warning("  – {Warning}", warning);
            }
        }
        else
        {
            Log.Information("✓ Configuration validation passed");
        }
    }

    private static void ValidateGlobalSettings(GlobalSettings settings, List<string> warnings)
    {
        if (settings.PollingIntervalSeconds < 5)
        {
            warnings.Add($"Global PollingIntervalSeconds is set to {settings.PollingIntervalSeconds}s which may be too aggressive. Minimum recommended: 5s");
        }
        else if (settings.PollingIntervalSeconds > 3600)
        {
            warnings.Add($"Global PollingIntervalSeconds is set to {settings.PollingIntervalSeconds}s which may miss changes. Maximum recommended: 3600s");
        }

        if (settings.RetryCount < 0)
        {
            warnings.Add($"Global RetryCount is set to {settings.RetryCount} which is invalid. Using default 3");
        }
        else if (settings.RetryCount > 10)
        {
            warnings.Add($"Global RetryCount is set to {settings.RetryCount} which may be excessive. Recommended: 3-5");
        }

        if (settings.RetryDelaySeconds < 1)
        {
            warnings.Add($"Global RetryDelaySeconds is set to {settings.RetryDelaySeconds}s which is too low. Minimum: 1s");
        }

        if (settings.MaxRecordsPerBatch < 100)
        {
            warnings.Add($"MaxRecordsPerBatch is set to {settings.MaxRecordsPerBatch} which may create too many API calls. Recommended: 100-1000");
        }
        else if (settings.MaxRecordsPerBatch > 10000)
        {
            warnings.Add($"MaxRecordsPerBatch is set to {settings.MaxRecordsPerBatch} which may create very large payloads. Recommended: 100-1000");
        }

        if (settings.MaxPayloadSizeBytes < 1024 * 1024) // 1MB
        {
            warnings.Add($"MaxPayloadSizeBytes is set to {settings.MaxPayloadSizeBytes / 1024}KB which may be too small. Recommended: 1-10MB");
        }
    }

    private static void ValidateEnvironment(EnvironmentConfig env, GlobalSettings globalSettings, List<string> errors, List<string> warnings)
    {
        var envName = env.Name;

        if (!SqlDialect.TryParse(env.Provider, out _))
        {
            errors.Add($"Environment '{envName}': unknown Provider '{env.Provider}'. Valid values: {SqlDialect.Supported}");
        }

        // Validate tracking objects
        if (env.ChangeTracking.TrackingObjects.Length == 0)
        {
            warnings.Add($"Environment '{envName}' has no tables configured");
        }
        else
        {
            foreach (var obj in env.ChangeTracking.TrackingObjects)
            {
                // Validate required fields
                if (string.IsNullOrWhiteSpace(obj.Name))
                {
                    errors.Add($"Environment '{envName}': Table has no name");
                }
                if (string.IsNullOrWhiteSpace(obj.Database))
                {
                    errors.Add($"Environment '{envName}': Table '{obj.Name}' has no database");
                }
                if (string.IsNullOrWhiteSpace(obj.TableName))
                {
                    errors.Add($"Environment '{envName}': Table '{obj.Name}' has no table");
                }
                if (string.IsNullOrWhiteSpace(obj.StoredProcedureName))
                {
                    errors.Add($"Environment '{envName}': Table '{obj.Name}' has no procedure");
                }

                // Validate connection string exists in environment
                if (!env.ConnectionStrings.ContainsKey(obj.Database))
                {
                    errors.Add($"Environment '{envName}': Table '{obj.Name}' references database '{obj.Database}', which is not defined under databases");
                }

                // Validate InitialSyncMode
                if (!string.IsNullOrEmpty(obj.InitialSyncMode) &&
                    !obj.InitialSyncMode.Equals("Full", StringComparison.OrdinalIgnoreCase) &&
                    !obj.InitialSyncMode.Equals("Incremental", StringComparison.OrdinalIgnoreCase))
                {
                    warnings.Add($"Environment '{envName}': Table '{obj.Name}' has invalid initial_sync '{obj.InitialSyncMode}'. Valid values: full, incremental");
                }
            }
        }

        // Validate API endpoints if API export is enabled
        var exportToApi = env.ChangeTracking.ExportToApi ?? globalSettings.ExportToApi;
        if (exportToApi)
        {
            if (env.ChangeTracking.ApiEndpoints.Length == 0)
            {
                warnings.Add($"Environment '{envName}': has no enabled destinations besides files");
            }
            else
            {
                foreach (var endpoint in env.ChangeTracking.ApiEndpoints)
                {
                    ValidateApiEndpoint(endpoint, envName, errors, warnings);
                }
            }
        }

        // Validate file export settings
        var exportToFile = env.ChangeTracking.ExportToFile ?? globalSettings.ExportToFile;
        if (exportToFile)
        {
            var filePath = env.ChangeTracking.FilePath ?? globalSettings.FilePath;
            if (string.IsNullOrWhiteSpace(filePath))
            {
                warnings.Add($"Environment '{envName}': has a file destination without a path");
            }
        }

        // Validate environment-specific overrides
        if (env.ChangeTracking.PollingIntervalSeconds.HasValue)
        {
            var interval = env.ChangeTracking.PollingIntervalSeconds.Value;
            if (interval < 5)
            {
                warnings.Add($"Environment '{envName}': polling.interval is set to {interval}s which may be too aggressive. Minimum recommended: 5s");
            }
            else if (interval > 3600)
            {
                warnings.Add($"Environment '{envName}': polling.interval is set to {interval}s which may miss changes. Maximum recommended: 3600s");
            }
        }

        if (env.ChangeTracking.RetryCount.HasValue)
        {
            var retryCount = env.ChangeTracking.RetryCount.Value;
            if (retryCount < 0)
            {
                warnings.Add($"Environment '{envName}': retry.count is set to {retryCount} which is invalid");
            }
            else if (retryCount > 10)
            {
                warnings.Add($"Environment '{envName}': retry.count is set to {retryCount} which may be excessive. Recommended: 3-5");
            }
        }

        if (env.ChangeTracking.RetryDelaySeconds.HasValue)
        {
            var retryDelay = env.ChangeTracking.RetryDelaySeconds.Value;
            if (retryDelay < 1)
            {
                warnings.Add($"Environment '{envName}': retry.delay is set to {retryDelay}s which is too low. Minimum: 1s");
            }
        }
    }

    private static void ValidateApiEndpoint(ApiEndpoint endpoint, string envName, List<string> errors, List<string> warnings)
    {
        var endpointName = endpoint.Key ?? "unnamed endpoint";

        // Validate message queue configuration
        if (!string.IsNullOrEmpty(endpoint.MessageQueueType))
        {
            if (endpoint.MessageQueue == null)
            {
                errors.Add($"Environment '{envName}': Destination '{endpointName}' has type '{endpoint.MessageQueueType}' but no queue settings");
                return;
            }

            ValidateMessageQueue(endpoint.MessageQueueType, endpoint.MessageQueue, envName, endpointName, errors, warnings);
        }
        else
        {
            // HTTP endpoint validation
            if (string.IsNullOrWhiteSpace(endpoint.Url))
            {
                errors.Add($"Environment '{envName}': Destination '{endpointName}' has no url");
            }
            else if (!Uri.TryCreate(endpoint.Url, UriKind.Absolute, out var uri))
            {
                errors.Add($"Environment '{envName}': Destination '{endpointName}' has invalid url '{endpoint.Url}'");
            }
            else if (uri.Scheme != "http" && uri.Scheme != "https")
            {
                warnings.Add($"Environment '{envName}': Destination '{endpointName}' uses non-HTTP(S) scheme '{uri.Scheme}'");
            }

            // Validate authentication
            ValidateAuth(endpoint.Auth, envName, endpointName, warnings);
        }
    }

    private static void ValidateMessageQueue(string queueType, MessageQueueConfig config, string envName, string endpointName, List<string> errors, List<string> warnings)
    {
        void Required(string label, params (string Name, string? Value)[] fields)
        {
            foreach (var (name, value) in fields)
                if (string.IsNullOrWhiteSpace(value))
                    errors.Add($"Environment '{envName}': {label} destination '{endpointName}' has no {name}");
        }

        // Exactly one of the two; both set is a warning naming the one that wins.
        void EitherOr(string label, (string Name, string? Value) a, (string Name, string? Value) b, string winner)
        {
            var hasA = !string.IsNullOrWhiteSpace(a.Value);
            var hasB = !string.IsNullOrWhiteSpace(b.Value);

            if (!hasA && !hasB)
                errors.Add($"Environment '{envName}': {label} destination '{endpointName}' must specify either {a.Name} or {b.Name}");
            else if (hasA && hasB)
                warnings.Add($"Environment '{envName}': {label} destination '{endpointName}' has both {a.Name} and {b.Name} specified. {winner} will be used");
        }

        // Both or neither; neither is a warning about the fallback.
        void Paired(string label, (string Name, string? Value) a, (string Name, string? Value) b, string noneMessage)
        {
            var hasA = !string.IsNullOrWhiteSpace(a.Value);
            var hasB = !string.IsNullOrWhiteSpace(b.Value);

            if (hasA != hasB)
                errors.Add($"Environment '{envName}': {label} destination '{endpointName}' has incomplete credentials. Both {a.Name} and {b.Name} must be provided, or neither");
            else if (!hasA)
                warnings.Add($"Environment '{envName}': {label} destination '{endpointName}' {noneMessage}");
        }

        switch (queueType.ToLower())
        {
            case "rabbitmq":
                Required("RabbitMQ", ("host", config.HostName));
                if (config.Port <= 0 || config.Port > 65535)
                    warnings.Add($"Environment '{envName}': RabbitMQ destination '{endpointName}' has invalid port {config.Port}. Using default 5672");
                EitherOr("RabbitMQ", ("queue", config.QueueName), ("exchange", config.Exchange), winner: "exchange");
                break;

            case "azureservicebus":
                Required("Azure Service Bus", ("connection_string", config.ConnectionString));
                EitherOr("Azure Service Bus", ("queue", config.QueueName), ("topic", config.TopicName), winner: "queue");
                break;

            case "awssqs":
                Required("AWS SQS", ("queue_url", config.QueueUrl));
                if (!string.IsNullOrWhiteSpace(config.QueueUrl) && !Uri.TryCreate(config.QueueUrl, UriKind.Absolute, out _))
                    errors.Add($"Environment '{envName}': AWS SQS destination '{endpointName}' has invalid queue_url '{config.QueueUrl}'");
                if (string.IsNullOrWhiteSpace(config.Region))
                    warnings.Add($"Environment '{envName}': AWS SQS destination '{endpointName}' has no region. Will use default region");
                Paired("AWS SQS", ("access_key_id", config.AccessKeyId), ("secret_access_key", config.SecretAccessKey),
                    "has no explicit credentials. Will use default AWS credential chain");
                break;

            case "azureeventhubs":
                Required("Azure Event Hubs", ("connection_string", config.ConnectionString), ("event_hub", config.EventHubName));
                break;

            case "kafka":
                Required("Kafka", ("bootstrap_servers", config.BootstrapServers), ("topic", config.Topic));
                Paired("Kafka", ("username", config.Username), ("password", config.Password),
                    "has no credentials. Connecting without authentication (PLAINTEXT)");
                break;

            default:
                errors.Add($"Environment '{envName}': Destination '{endpointName}' has unsupported type '{queueType}'. Valid types: rabbitmq, azureservicebus, awssqs, azureeventhubs, kafka");
                break;
        }
    }

    private static void ValidateAuth(ApiAuth? auth, string envName, string endpointName, List<string> warnings)
    {
        if (auth == null)
        {
            warnings.Add($"Environment '{envName}': Destination '{endpointName}' has no authentication configured");
            return;
        }

        if (string.IsNullOrWhiteSpace(auth.Type))
        {
            warnings.Add($"Environment '{envName}': Destination '{endpointName}' has auth but no type");
            return;
        }

        switch (auth.Type.ToLower())
        {
            case "bearer":
                if (string.IsNullOrWhiteSpace(auth.Token))
                {
                    warnings.Add($"Environment '{envName}': Destination '{endpointName}' uses bearer auth but token is not set");
                }
                break;

            case "basic":
                if (string.IsNullOrWhiteSpace(auth.Username) || string.IsNullOrWhiteSpace(auth.Password))
                {
                    warnings.Add($"Environment '{envName}': Destination '{endpointName}' uses basic auth but username or password is not set");
                }
                break;

            case "apikey":
                if (string.IsNullOrWhiteSpace(auth.ApiKey))
                {
                    warnings.Add($"Environment '{envName}': Destination '{endpointName}' uses apikey auth but api_key is not set");
                }
                break;

            case "oauth2clientcredentials":
                if (string.IsNullOrWhiteSpace(auth.TokenEndpoint))
                {
                    warnings.Add($"Environment '{envName}': Destination '{endpointName}' uses oauth2 auth but token_endpoint is not set");
                }
                if (string.IsNullOrWhiteSpace(auth.ClientId) || string.IsNullOrWhiteSpace(auth.ClientSecret))
                {
                    warnings.Add($"Environment '{envName}': Destination '{endpointName}' uses oauth2 auth but client_id or client_secret is not set");
                }
                break;

            default:
                warnings.Add($"Environment '{envName}': Destination '{endpointName}' has unsupported auth type '{auth.Type}'. Valid types: bearer, basic, apikey, oauth2");
                break;
        }
    }
}