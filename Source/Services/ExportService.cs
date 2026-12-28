using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Trignis.Helpers;
using Trignis.Models;

namespace Trignis.Services;

/// <summary>Which target failed, and why. One entry per export destination.</summary>
public sealed record ExportFailure(string Target, Exception Error);

/// <summary>
/// Sends the change payload to all configured destinations. Returns failures to the caller.
/// </summary>
public sealed class ExportService
{
    private readonly ILogger<ExportService> _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly MessageQueueService _messageQueueService;
    private readonly OAuth2TokenService _oauth2TokenService;
    private readonly RetryPolicies _retryPolicies;
    private readonly GlobalSettings _globalSettings;
    private readonly long _maxExportDirectorySizeBytes;

    public ExportService(
        ILogger<ExportService> logger,
        IHttpClientFactory httpClientFactory,
        MessageQueueService messageQueueService,
        OAuth2TokenService oauth2TokenService,
        RetryPolicies retryPolicies,
        IOptions<GlobalSettings> globalSettings)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _messageQueueService = messageQueueService;
        _oauth2TokenService = oauth2TokenService;
        _retryPolicies = retryPolicies;
        _globalSettings = globalSettings.Value;
        _maxExportDirectorySizeBytes = _globalSettings.FilePathSizeLimit * 1024L * 1024L;
    }

    private const string FileTarget = "FILE";

    private readonly ConcurrentDictionary<string, DateTime> _failingHttpEndpoints = new();

    /// <summary>Key of the export counters served on <c>/metrics</c>: environment, table, destination.</summary>
    public readonly record struct ExportKey(string Environment, string Table, string Destination);

    // In memory: reset on restart, which Prometheus counters allow
    private readonly ConcurrentDictionary<ExportKey, long> _rowsExported = new();
    private readonly ConcurrentDictionary<ExportKey, long> _exportFailures = new();

    public IReadOnlyDictionary<ExportKey, long> RowsExported => _rowsExported;
    public IReadOnlyDictionary<ExportKey, long> ExportFailures => _exportFailures;

    private static void Count(ConcurrentDictionary<ExportKey, long> counter, EnvironmentConfig environment, TrackingObject trackingObject, string target, long n) =>
        counter.AddOrUpdate(new ExportKey(environment.Name, trackingObject.Name, target), n, (_, total) => total + n);

    /// <summary>Health key for an HTTP endpoint.</summary>
    public static string HttpHealthKey(EnvironmentConfig environment, ApiEndpoint endpoint) =>
        $"http:{environment.Name}/{endpoint.Key ?? "unnamed"}";

    /// <summary>HTTP endpoints with a failed last export.</summary>
    public IReadOnlyCollection<string> FailingHttpEndpoints() => _failingHttpEndpoints.Keys.ToList();

    // ponytail: endpoints without a Key share the name "unnamed"; a replay for one resends to all. Set a Key per endpoint.
    private static string TargetName(ApiEndpoint endpoint) =>
        $"{(string.IsNullOrEmpty(endpoint.MessageQueueType) ? "HTTP" : "MQ")}:{endpoint.Key ?? "unnamed"}";

    private bool FileEnabled(EnvironmentConfig environment) =>
        environment.ChangeTracking.ExportToFile ?? _globalSettings.ExportToFile;

    private ApiEndpoint[] EnabledEndpoints(EnvironmentConfig environment) =>
        (environment.ChangeTracking.ExportToApi ?? _globalSettings.ExportToApi)
            ? environment.ChangeTracking.ApiEndpoints ?? Array.Empty<ApiEndpoint>()
            : Array.Empty<ApiEndpoint>();

    /// <summary>Names of the destinations an export for this environment would write to.</summary>
    public IReadOnlySet<string> ConfiguredTargets(EnvironmentConfig environment)
    {
        var targets = new HashSet<string>(EnabledEndpoints(environment).Select(TargetName), StringComparer.Ordinal);
        if (FileEnabled(environment)) targets.Add(FileTarget);
        return targets;
    }

    /// <param name="onlyTargets">Restricts the export to these destinations. Null means all of them.</param>
    public async Task<IReadOnlyList<ExportFailure>> ExportAsync(
        EnvironmentConfig environment, TrackingObject trackingObject, JsonElement data, CancellationToken stoppingToken,
        IReadOnlyCollection<string>? onlyTargets = null)
    {
        var failures = new List<ExportFailure>();

        bool Wanted(string target) => onlyTargets == null || onlyTargets.Contains(target);

        var exportToFile = FileEnabled(environment) && Wanted(FileTarget);
        var retryPolicy = _retryPolicies.For(environment);

        var apiEndpoints = EnabledEndpoints(environment).Where(e => Wanted(TargetName(e))).ToArray();
        var totalExports = (exportToFile ? 1 : 0) + apiEndpoints.Length;
        var currentExportIndex = 0;
        var rows = data.ValueKind == JsonValueKind.Array ? data.GetArrayLength() : 1;

        // Same payload, same id: a replay sends the stored payload again, so receivers can drop the duplicate
        var payloadHash = DeadLetterService.PayloadHash(JsonSerializer.Serialize(data));

        if (exportToFile)
        {
            currentExportIndex++;
            var prefix = currentExportIndex == totalExports ? "└─" : "├─";

            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                var filePath = await retryPolicy.ExecuteAsync(
                    async _ => await ExportToFileAsync(environment, trackingObject, data), stoppingToken);
                _logger.LogInformation($"[{environment.Name}]  {prefix} [FILE] Exported to: {filePath}");
                Count(_rowsExported, environment, trackingObject, FileTarget, rows);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogDebug($"[{environment.Name}]  {prefix} File export cancelled due to shutdown");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, $"[{environment.Name}]  {prefix} [FILE] Export FAILED: {ex.Message}");
                failures.Add(new ExportFailure(FileTarget, ex));
                Count(_exportFailures, environment, trackingObject, FileTarget, 1);
            }
        }

        foreach (var endpoint in apiEndpoints)
        {
            currentExportIndex++;
            var prefix = currentExportIndex == totalExports ? "└─" : "├─";
            var isQueue = !string.IsNullOrEmpty(endpoint.MessageQueueType);

            stoppingToken.ThrowIfCancellationRequested();

            // ponytail: persists across retries (a failure in batch 3 resumes at batch 3); a dead-lettered payload replays whole, store the offset if required.
            var batchesSent = 0;

            try
            {
                await retryPolicy.ExecuteAsync(async _ =>
                {
                    if (isQueue)
                    {
                        await _messageQueueService.SendToQueueAsync(endpoint, data, stoppingToken);
                        return;
                    }

                    var recordCount = data.GetArrayLength();
                    var maxRecordsPerBatch = _globalSettings.MaxRecordsPerBatch;

                    if (_globalSettings.EnablePayloadBatching && recordCount > maxRecordsPerBatch)
                    {
                        var batches = data.EnumerateArray()
                            .Select((record, index) => new { record, index })
                            .GroupBy(x => x.index / maxRecordsPerBatch)
                            .Select(g => g.Select(x => x.record).ToArray())
                            .ToList();

                        _logger.LogDebug($"[{environment.Name}] Batching {recordCount} records into {batches.Count} batches");

                        for (int i = batchesSent; i < batches.Count; i++)
                        {
                            using var batchDocument = JsonDocument.Parse(JsonSerializer.Serialize(batches[i]));
                            await SendHttpRequestAsync(endpoint, trackingObject, environment, batchDocument.RootElement, i + 1, batches.Count, $"{payloadHash}-{i + 1}", stoppingToken);
                            batchesSent = i + 1;
                        }
                    }
                    else
                    {
                        await SendHttpRequestAsync(endpoint, trackingObject, environment, data, null, null, $"{payloadHash}-1", stoppingToken);
                    }
                }, stoppingToken);

                if (isQueue)
                {
                    _logger.LogInformation($"[{environment.Name}]  {prefix} [MQ] Exported to {endpoint.MessageQueueType} {endpoint.MessageQueueTarget()}");
                }
                else
                {
                    _failingHttpEndpoints.TryRemove(HttpHealthKey(environment, endpoint), out _);
                    _logger.LogInformation($"[{environment.Name}]  {prefix} [HTTP] Exported to endpoint '{endpoint.Key ?? "unnamed"}': {endpoint.Url}");
                }
                Count(_rowsExported, environment, trackingObject, TargetName(endpoint), rows);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogDebug($"[{environment.Name}]  {prefix} Export cancelled due to shutdown");
                throw;
            }
            catch (Exception ex)
            {
                var exportType = isQueue ? "MQ" : "HTTP";
                if (!isQueue)
                    _failingHttpEndpoints[HttpHealthKey(environment, endpoint)] = DateTime.UtcNow;
                _logger.LogError(ex, $"[{environment.Name}]  {prefix} [{exportType}] Export FAILED: {ex.Message}");
                failures.Add(new ExportFailure(TargetName(endpoint), ex));
                Count(_exportFailures, environment, trackingObject, TargetName(endpoint), 1);
            }
        }

        return failures;
    }

    /// <summary>Writes the export and returns the path it resolved the template to.</summary>
    private async Task<string> ExportToFileAsync(EnvironmentConfig environment, TrackingObject trackingObject, JsonElement data)
    {
        var filePathTemplate = environment.ChangeTracking.FilePath ?? _globalSettings.FilePath;
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var filePath = ResolveFilePath(filePathTemplate, timestamp, trackingObject.Name, trackingObject.Database, environment.Name);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true });
        var exportRoot = ExportRoot(filePathTemplate);
        filePath = await WriteNewFileAsync(filePath, json, Path.Combine(exportRoot ?? directory ?? ".", TempDirName));

        // Don't log here - caller logs with proper context

        if (exportRoot != null)
            CleanupOldFiles(exportRoot, _maxExportDirectorySizeBytes);

        return filePath;
    }

    /// <summary>Fills the placeholders. Throws if a name with <c>..</c> or a rooted name leaves the fixed directory of the template.</summary>
    internal static string ResolveFilePath(string template, string timestamp, string objectName, string database, string environment)
    {
        var filePath = template
            .Replace("{timestamp}", timestamp)
            .Replace("{object}", objectName)
            .Replace("{database}", database)
            .Replace("{environment}", environment);

        var placeholder = template.IndexOf('{');
        if (placeholder < 0)
            return filePath;

        var separator = template.LastIndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], placeholder);
        var root = Path.GetFullPath(separator < 0 ? "." : template[..(separator + 1)]);
        if (!Path.EndsInDirectorySeparator(root))
            root += Path.DirectorySeparatorChar;

        return Path.GetFullPath(filePath).StartsWith(root, StringComparison.Ordinal)
            ? filePath
            : throw new InvalidOperationException($"Export path '{filePath}' is outside '{root}'. Remove '..' or the leading slash from the object, database or environment name.");
    }

    /// <summary>
    /// Directory that the size limit applies to: the fixed part of the template before the first placeholder. Returns null if that directory is the working directory.
    /// </summary>
    internal static string? ExportRoot(string filePathTemplate)
    {
        var placeholder = filePathTemplate.IndexOf('{');
        var fixedPrefix = placeholder < 0 ? filePathTemplate : filePathTemplate[..placeholder];
        var directory = Path.GetDirectoryName(fixedPrefix);

        return string.IsNullOrEmpty(directory) ? null : directory;
    }

    private async Task SendHttpRequestAsync(
        ApiEndpoint endpoint,
        TrackingObject trackingObject,
        EnvironmentConfig environment,
        JsonElement data,
        int? batchNumber,
        int? totalBatches,
        string deliveryId,
        CancellationToken stoppingToken)
    {
        var timestamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var apiUrl = endpoint.Url?
            .Replace("{timestamp}", Uri.EscapeDataString(timestamp))
            .Replace("{object}", Uri.EscapeDataString(trackingObject.Name))
            .Replace("{database}", Uri.EscapeDataString(trackingObject.Database))
            .Replace("{environment}", Uri.EscapeDataString(environment.Name))
            .Replace("{key}", Uri.EscapeDataString(endpoint.Key ?? ""));

        if (string.IsNullOrEmpty(apiUrl))
            throw new InvalidOperationException("API URL is required for HTTP endpoints");

        using var client = _httpClientFactory.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(30);

        string? oauthCacheKey = null;

        // Add authentication
        if (endpoint.Auth != null)
        {
            switch (endpoint.Auth.Type?.ToLower())
            {
                case "bearer":
                    if (!string.IsNullOrEmpty(endpoint.Auth.Token))
                    {
                        client.DefaultRequestHeaders.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", endpoint.Auth.Token);
                    }
                    break;
                case "basic":
                    if (!string.IsNullOrEmpty(endpoint.Auth.Username) && !string.IsNullOrEmpty(endpoint.Auth.Password))
                    {
                        var credentials = Convert.ToBase64String(
                            Encoding.UTF8.GetBytes($"{endpoint.Auth.Username}:{endpoint.Auth.Password}"));
                        client.DefaultRequestHeaders.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", credentials);
                    }
                    break;
                case "apikey":
                    var apiKey = endpoint.Auth.ApiKey;
                    var headerName = endpoint.Auth.HeaderName ?? "X-API-Key";
                    if (!string.IsNullOrEmpty(apiKey))
                    {
                        client.DefaultRequestHeaders.Add(headerName, apiKey);
                    }
                    break;
                case "oauth2clientcredentials":
                    // Cache key includes every value that selects the token: a changed scope or token endpoint gets a new token.
                    oauthCacheKey = $"{environment.Name}/{endpoint.Key ?? "default"}_{endpoint.Auth.ClientId}_{endpoint.Auth.TokenEndpoint}_{endpoint.Auth.Scope}";
                    var token = await _oauth2TokenService.GetAccessTokenAsync(endpoint.Auth, oauthCacheKey, stoppingToken);
                    if (!string.IsNullOrEmpty(token))
                    {
                        client.DefaultRequestHeaders.Authorization =
                            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                    }
                    break;
            }
        }

        // Add custom headers
        if (endpoint.CustomHeaders != null)
        {
            foreach (var header in endpoint.CustomHeaders)
            {
                var headerValue = header.Value
                    .Replace("{timestamp}", timestamp)
                    .Replace("{object}", trackingObject.Name)
                    .Replace("{database}", trackingObject.Database)
                    .Replace("{environment}", environment.Name)
                    .Replace("{guid}", Guid.NewGuid().ToString());

                if (batchNumber.HasValue && totalBatches.HasValue)
                {
                    headerValue = headerValue
                        .Replace("{batch}", batchNumber.Value.ToString())
                        .Replace("{totalbatches}", totalBatches.Value.ToString());
                }

                client.DefaultRequestHeaders.Add(header.Key, headerValue);
            }
        }

        // Add batch info to headers if batching
        if (batchNumber.HasValue && totalBatches.HasValue)
        {
            client.DefaultRequestHeaders.Add("X-Batch-Number", batchNumber.Value.ToString());
            client.DefaultRequestHeaders.Add("X-Total-Batches", totalBatches.Value.ToString());
        }

        var jsonContent = JsonSerializer.Serialize(data);

        client.DefaultRequestHeaders.Add("X-Trignis-Delivery", deliveryId);
        if (endpoint.SigningSecret is { Length: > 0 } signingSecret)
            client.DefaultRequestHeaders.Add("X-Trignis-Signature", Signature(signingSecret, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), jsonContent));

        HttpContent content;
        int payloadBytes;

        // Apply compression if enabled
        if (endpoint.EnableCompression)
        {
            var compressedBytes = Gzip.Compress(jsonContent);
            content = new ByteArrayContent(compressedBytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            content.Headers.ContentEncoding.Add("gzip");
            payloadBytes = compressedBytes.Length;
            _logger.LogDebug($"[{environment.Name}] Compressed payload from {jsonContent.Length} to {compressedBytes.Length} bytes");
        }
        else
        {
            content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
            payloadBytes = Encoding.UTF8.GetByteCount(jsonContent);
        }

        // Size of the serialized body. Not an HttpRequestException: the retry policy skips it and the caller dead-letters the batch.
        if (payloadBytes > _globalSettings.MaxPayloadSizeBytes)
        {
            throw new InvalidOperationException(
                $"Payload for endpoint '{endpoint.Key ?? apiUrl}' is {payloadBytes} bytes, over the MaxPayloadSizeBytes limit of {_globalSettings.MaxPayloadSizeBytes}. " +
                "Lower MaxRecordsPerBatch, enable EnablePayloadBatching, or raise the limit.");
        }

        using var response = await client.PostAsync(apiUrl, content, stoppingToken);

        // A rejected token is not going to start working; drop it so the retry asks for a new one.
        if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && oauthCacheKey != null)
            _oauth2TokenService.Invalidate(oauthCacheKey);

        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"API export to '{endpoint.Key ?? apiUrl}' failed with status {response.StatusCode}");
        }

        // A 301, 302 or 303 turns the POST into a GET without the payload.
        if (response.RequestMessage?.Method != HttpMethod.Post)
        {
            throw new HttpRequestException(
                $"API export to '{endpoint.Key ?? apiUrl}' was redirected to {response.RequestMessage?.RequestUri} without its payload. Set the endpoint URL to the final address.");
        }

        // Don't log here - caller logs with proper context
    }

    /// <summary>Unfinished exports; outside the folders consumers watch.</summary>
    internal const string TempDirName = ".trignis-tmp";

    /// <summary>Writes atomically; suffixes -1, -2 when the name is taken.</summary>
    internal static async Task<string> WriteNewFileAsync(string filePath, string content, string tempDir)
    {
        // Same volume as the export root: the rename is atomic.
        var tempInfo = Directory.CreateDirectory(tempDir);
        // The dot prefix hides it elsewhere.
        if (OperatingSystem.IsWindows() && !tempInfo.Attributes.HasFlag(FileAttributes.Hidden))
            tempInfo.Attributes |= FileAttributes.Hidden;
        var temp = Path.Combine(tempDir, $"{Guid.NewGuid():N}.tmp");
        await File.WriteAllTextAsync(temp, content);

        var directory = Path.GetDirectoryName(filePath) ?? "";
        var name = Path.GetFileNameWithoutExtension(filePath);
        var extension = Path.GetExtension(filePath);
        for (var attempt = 0; ; attempt++)
        {
            var target = attempt == 0 ? filePath : Path.Combine(directory, $"{name}-{attempt}{extension}");
            try
            {
                File.Move(temp, target, overwrite: false);
                return target;
            }
            catch (IOException) when (File.Exists(target) && attempt < 100)
            {
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }
    }

    private void CleanupOldFiles(string basePath, long maxSizeBytes)
    {
        if (!Directory.Exists(basePath))
            return;

        var allFiles = Directory.EnumerateFiles(basePath, "*", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}{TempDirName}{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(f => new FileInfo(f))
            .OrderBy(f => f.CreationTime)
            .ToList();

        long currentSize = allFiles.Sum(f => f.Length);
        if (currentSize <= maxSizeBytes) return;

        _logger.LogInformation($"Export directory size {currentSize / 1024 / 1024} MB exceeds limit {maxSizeBytes / 1024 / 1024} MB. Cleaning up old files...");

        foreach (var file in allFiles)
        {
            if (currentSize <= maxSizeBytes) break;
            try
            {
                file.Delete();
                currentSize -= file.Length;
                _logger.LogInformation($"Deleted old export file: {file.FullName}");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, $"Failed to delete file {file.FullName}");
            }
        }
    }

    /// <summary><c>t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256 of "t.body"&gt;</c> over the uncompressed body. The timestamp lets receivers reject old requests.</summary>
    internal static string Signature(string secret, long timestamp, string body) =>
        $"t={timestamp},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{body}")))}";
}
