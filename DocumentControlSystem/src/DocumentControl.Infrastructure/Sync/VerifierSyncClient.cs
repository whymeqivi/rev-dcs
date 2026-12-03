using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocumentControl.Application.Security;
using DocumentControl.Application.Sync;
using Microsoft.Extensions.Logging;

namespace DocumentControl.Infrastructure.Sync;

/// <summary>
/// HTTP client that sends signed Ed25519 synchronization batches to Verifier edge nodes.
/// </summary>
public sealed class VerifierSyncClient : IVerifierSyncClient
{
    private readonly HttpClient _http;
    private readonly IEd25519Signer _signer;
    private readonly ILogger<VerifierSyncClient> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public VerifierSyncClient(
        HttpClient http,
        IEd25519Signer signer,
        ILogger<VerifierSyncClient> logger)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _signer = signer ?? throw new ArgumentNullException(nameof(signer));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public async Task<SyncDispatchResult> SendBatchAsync(
        string baseUrl,
        string routeToken,
        IReadOnlyList<SyncVersionItem> items,
        int timeoutSeconds,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeToken);

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            _logger.LogWarning("Отклонён небезопасный BaseUrl узла (разрешены только HTTP/HTTPS): {BaseUrl}", baseUrl);
            return new SyncDispatchResult(false, "Недопустимый протокол BaseUrl (разрешены только http:// и https://)");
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
            }).ToArray()
        };

        string bodyJson = JsonSerializer.Serialize(payload, JsonOpts);
        string timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        string nonce = GenerateNonce();
        string signature = _signer.SignCanonicalPayload(timestamp, nonce, bodyJson);

        var url = $"{baseUrl.TrimEnd('/')}/api/v1/sync-{routeToken}";

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(bodyJson, Encoding.UTF8, "application/json")
        };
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
                    "Sync batch ({Count} items) dispatched to {BaseUrl}. Status: {Status}",
                    items.Count, baseUrl, response.StatusCode);
                return new SyncDispatchResult(true);
            }

            string error = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
            _logger.LogWarning("Sync batch dispatch failed for {BaseUrl}: {Error}", baseUrl, error);
            return new SyncDispatchResult(false, error);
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
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(healthRouteToken);

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            _logger.LogWarning("Отклонён небезопасный BaseUrl узла при проверке пульса: {BaseUrl}", baseUrl);
            return false;
        }

        var url = $"{baseUrl.TrimEnd('/')}/api/v1/health-{healthRouteToken}";

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds > 0 ? timeoutSeconds : 10));

        try
        {
            using var response = await _http.GetAsync(url, cts.Token);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            _logger.LogDebug("Health check failed for {BaseUrl}: {Reason}", baseUrl, ex.Message);
            return false;
        }
    }

    private static string GenerateNonce()
    {
        // 24 random bytes → 48 hex chars (within 16-64 char nonce constraint)
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
    }
}
