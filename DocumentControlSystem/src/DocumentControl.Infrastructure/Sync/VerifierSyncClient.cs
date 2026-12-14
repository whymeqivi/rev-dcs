using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Security;
using DocumentControl.Application.Sync;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocumentControl.Infrastructure.Sync;

/// <summary>
/// HTTP client that sends signed Ed25519 Sync v2 batches to Verifier edge nodes
/// with SSRF URL/IP/redirect validation (M-7, M-10).
/// </summary>
public sealed class VerifierSyncClient : IVerifierSyncClient
{
    public const string SigVersionHeader = "X-DCS-Sig-Version";
    public const string SigVersionValue = "2";

    private readonly HttpClient _http;
    private readonly IEd25519Signer _signer;
    private readonly ILogger<VerifierSyncClient> _logger;
    private readonly IOptionsMonitor<VerifierNodesOptions>? _nodesOptions;
    private readonly IConfiguration? _configuration;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public VerifierSyncClient(
        HttpClient http,
        IEd25519Signer signer,
        ILogger<VerifierSyncClient> logger,
        IOptionsMonitor<VerifierNodesOptions>? nodesOptions = null,
        IConfiguration? configuration = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _signer = signer ?? throw new ArgumentNullException(nameof(signer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _nodesOptions = nodesOptions;
        _configuration = configuration;
    }

    /// <inheritdoc/>
    public Task<SyncDispatchResult> SendBatchAsync(
        string baseUrl,
        string routeToken,
        IReadOnlyList<SyncVersionItem> items,
        int timeoutSeconds,
        CancellationToken ct)
        => SendBatchAsync(baseUrl, routeToken, items, timeoutSeconds, forceOverwrite: false, ct);

    /// <inheritdoc/>
    public async Task<SyncDispatchResult> SendBatchAsync(
        string baseUrl,
        string routeToken,
        IReadOnlyList<SyncVersionItem> items,
        int timeoutSeconds,
        bool forceOverwrite,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeToken);

        string trimmedToken = routeToken.Trim();
        if (!VerifierNodeUrlValidator.IsValidRouteTokenSegment(trimmedToken))
        {
            _logger.LogWarning("Отклонён небезопасный RouteToken узла: {BaseUrl}", baseUrl);
            return new SyncDispatchResult(false, "Недопустимый формат RouteToken узла.");
        }

        var urlValidation = await ValidateNodeBaseUrlAsync(baseUrl, ct);
        if (!urlValidation.IsValid)
        {
            _logger.LogWarning("Отклонён небезопасный BaseUrl узла (SSRF-защита M-10): {BaseUrl}. Причина: {Reason}",
                baseUrl, urlValidation.ErrorMessage);
            return new SyncDispatchResult(false, urlValidation.ErrorMessage);
        }

        var payload = new
        {
            versions = items.Select(i => new
            {
                id = i.Id,
                packageName = i.PackageName,
                sequenceNumber = i.SequenceNumber,
                rawSourceName = i.RawSourceName,
                isFolder = i.IsFolder,
                status = i.Status,
                publishedAt = i.PublishedAt,
                obsoletedAt = i.ObsoletedAt,
                supersededById = i.SupersededById,
                fileHashSha256 = i.FileHashSha256,
                fileSizeBytes = i.FileSizeBytes,
                note = i.Note,
                // Backward-compatibility properties
                versionId = i.Id,
                drawingId = i.DrawingId,
                timestampUtc = i.TimestampUtc
            }).ToArray(),
            forceOverwrite
        };

        string cleanBaseUrl = baseUrl.Trim().TrimEnd('/');
        var requestUri = new Uri($"{cleanBaseUrl}/api/v1/sync-{trimmedToken}", UriKind.Absolute);
        string requestPath = requestUri.AbsolutePath;
        string targetAuthority = VerifierNodeUrlValidator.FormatNormalizedAuthority(requestUri);

        string bodyJson = JsonSerializer.Serialize(payload, JsonOpts);
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        string nonce = GenerateNonce();
        string signature = _signer.SignCanonicalPayloadV2(
            HttpMethod.Post.Method,
            requestPath,
            targetAuthority,
            timestamp,
            nonce,
            bodyJson);

        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation(SigVersionHeader, SigVersionValue);
        request.Headers.TryAddWithoutValidation("X-DCS-Timestamp", timestamp);
        request.Headers.TryAddWithoutValidation("X-DCS-Nonce", nonce);
        request.Headers.TryAddWithoutValidation("X-DCS-Signature", signature);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds > 0 ? timeoutSeconds : 10));

        try
        {
            using var response = await _http.SendAsync(request, cts.Token);

            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Sync v2 batch ({Count} items, ForceOverwrite={Force}) dispatched to {BaseUrl}. Status: {Status}",
                    items.Count, forceOverwrite, baseUrl, response.StatusCode);
                return new SyncDispatchResult(true, HttpStatusCode: (int)response.StatusCode);
            }

            int statusCode = (int)response.StatusCode;
            string error = $"HTTP {statusCode} {response.ReasonPhrase}";
            _logger.LogWarning("Sync v2 batch dispatch failed for {BaseUrl}: {Error}", baseUrl, error);
            return new SyncDispatchResult(false, error, statusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new SyncDispatchResult(false, "Cancelled");
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Sync dispatch timed out for {BaseUrl}", baseUrl);
            return new SyncDispatchResult(false, "Timeout");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning("Sync dispatch HTTP error for {BaseUrl}: {Reason}", baseUrl, ex.Message);
            _logger.LogDebug(ex, "Sync dispatch HTTP error details for {BaseUrl}", baseUrl);
            return new SyncDispatchResult(false, ex.Message);
        }
    }

    /// <inheritdoc/>
    public async Task<bool> CheckHealthAsync(
        string baseUrl,
        string healthRouteToken,
        int timeoutSeconds,
        CancellationToken ct)
    {
        var probe = await CheckHealthDetailedAsync(baseUrl, healthRouteToken, timeoutSeconds, ct);
        return probe.IsOnline;
    }

    /// <inheritdoc/>
    public async Task<NodeHealthProbeResult> CheckHealthDetailedAsync(
        string baseUrl,
        string healthRouteToken,
        int timeoutSeconds,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(healthRouteToken);

        string trimmedToken = healthRouteToken.Trim();
        if (!VerifierNodeUrlValidator.IsValidRouteTokenSegment(trimmedToken))
        {
            _logger.LogWarning("Отклонён небезопасный HealthRouteToken узла: {BaseUrl}", baseUrl);
            return new NodeHealthProbeResult(false, ErrorMessage: "Недопустимый формат HealthRouteToken узла.");
        }

        var urlValidation = await ValidateNodeBaseUrlAsync(baseUrl, ct);
        if (!urlValidation.IsValid)
        {
            _logger.LogWarning("Отклонён небезопасный BaseUrl узла при проверке пульса (SSRF-защита M-10): {BaseUrl}. Причина: {Reason}",
                baseUrl, urlValidation.ErrorMessage);
            return new NodeHealthProbeResult(false, ErrorMessage: urlValidation.ErrorMessage);
        }

        string cleanBaseUrl = baseUrl.Trim().TrimEnd('/');
        var url = $"{cleanBaseUrl}/api/v1/health-{trimmedToken}";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds > 0 ? timeoutSeconds : 10));

        try
        {
            using var response = await _http.GetAsync(url, cts.Token);
            int statusCode = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                return new NodeHealthProbeResult(true, statusCode);
            }

            return new NodeHealthProbeResult(false, statusCode, $"HTTP {statusCode} {response.ReasonPhrase}");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _logger.LogDebug("Health check failed for {BaseUrl}: {Reason}", baseUrl, ex.Message);
            return new NodeHealthProbeResult(false, ErrorMessage: ex.Message);
        }
    }

    private Task<UrlValidationResult> ValidateNodeBaseUrlAsync(string baseUrl, CancellationToken ct)
    {
        var opts = _nodesOptions?.CurrentValue;
        bool isProduction = IsProductionEnvironment();
        string? authority = VerifierNodeUrlValidator.TryGetNormalizedAuthority(baseUrl);
        bool isExistingStartupLoopback = authority is not null &&
                                         opts?.StartupAllowedLoopbackAuthorities.Contains(authority) == true;
        bool configAllowLoopback = (opts?.AllowLoopbackNodes == true) ||
                                   (_configuration?.GetValue<bool>("VerifierNodes:AllowLoopbackNodes", false) == true) ||
                                   (_configuration?.GetValue<bool>("AllowLoopbackNodes", false) == true);
        bool allowLoopback = !isProduction ||
                             configAllowLoopback ||
                             isExistingStartupLoopback;

        return VerifierNodeUrlValidator.ValidateBaseUrlAsync(baseUrl, allowLoopback, resolveDns: true, ct);
    }

    private bool IsProductionEnvironment()
    {
        if (_configuration is null && _nodesOptions is null)
            return false;

        string? env = _configuration?["environment"]
            ?? _configuration?["ASPNETCORE_ENVIRONMENT"]
            ?? _configuration?["DOTNET_ENVIRONMENT"]
            ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT")
            ?? Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT");

        if (string.IsNullOrWhiteSpace(env))
        {
            return true;
        }

        return string.Equals(env.Trim(), "Production", StringComparison.OrdinalIgnoreCase);
    }

    private static string GenerateNonce()
    {
        // 24 random bytes → 48 hex chars (within 16-64 char nonce constraint)
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    }
}
