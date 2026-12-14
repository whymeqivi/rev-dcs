using System.Net;
using System.Text;
using System.Text.Json;
using DocumentControl.Application.Security;
using DocumentControl.Domain.Entities;
using DocumentControl.Verifier.Api;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Harness;

public sealed class TestSyncOutboxWorker
{
    private readonly IEd25519Signer _signer;
    private readonly IOptionsMonitor<VerifierNodesOptions> _nodesOptions;
    private readonly Func<VerifierNodeConfig, HttpClient> _clientFactory;
    private readonly ILogger<TestSyncOutboxWorker> _logger;
    private readonly List<SyncOutboxMessage> _outboxStore;
    private readonly List<DocumentVersion> _versionStore;
    private readonly Dictionary<Guid, string> _packageNames;

    public TestSyncOutboxWorker(
        IEd25519Signer signer,
        IOptionsMonitor<VerifierNodesOptions> nodesOptions,
        Func<VerifierNodeConfig, HttpClient> clientFactory,
        List<SyncOutboxMessage> outboxStore,
        List<DocumentVersion> versionStore,
        Dictionary<Guid, string> packageNames,
        ILogger<TestSyncOutboxWorker>? logger = null)
    {
        _signer = signer;
        _nodesOptions = nodesOptions;
        _clientFactory = clientFactory;
        _outboxStore = outboxStore;
        _versionStore = versionStore;
        _packageNames = packageNames;
        _logger = logger ?? NullLogger<TestSyncOutboxWorker>.Instance;
    }

    public async Task<int> ProcessBatchAsync(CancellationToken ct = default)
    {
        var enabledNodes = _nodesOptions.CurrentValue.VerifierNodes
            .Where(n => n.IsEnabled)
            .ToList();

        if (enabledNodes.Count == 0)
        {
            _logger.LogInformation("No enabled Verifier nodes configured; worker yielding");
            return 0;
        }

        DateTime now = DateTime.UtcNow;
        var pendingMessages = _outboxStore
            .Where(m => m.Status == SyncOutboxStatus.Pending ||
                       (m.Status == SyncOutboxStatus.Failed && m.NextRetryAt.HasValue && m.NextRetryAt.Value <= now))
            .Take(500)
            .ToList();

        if (pendingMessages.Count == 0)
        {
            return 0;
        }

        // Map messages to SyncVersionItemDto
        var items = new List<SyncVersionItemDto>();
        foreach (var msg in pendingMessages)
        {
            var version = _versionStore.FirstOrDefault(v => v.Id == msg.VersionId);
            if (version == null)
            {
                continue;
            }

            string pkgName = _packageNames.TryGetValue(version.PackageId, out var name) ? name : "Unknown";

            int? supersededBy = null;
            if (version.Status == Domain.Enums.VersionStatus.Obsolete)
            {
                var newer = _versionStore
                    .Where(v => v.PackageId == version.PackageId && v.SequenceNumber > version.SequenceNumber && v.Status != Domain.Enums.VersionStatus.Error)
                    .OrderBy(v => v.SequenceNumber)
                    .FirstOrDefault();
                supersededBy = newer?.Id;
            }

            items.Add(new SyncVersionItemDto
            {
                Id = version.Id,
                PackageName = pkgName,
                SequenceNumber = version.SequenceNumber,
                RawSourceName = version.RawSourceName,
                IsFolder = version.IsFolder,
                Status = (int)version.Status,
                PublishedAt = version.PublishedAt,
                ObsoletedAt = version.ObsoletedAt,
                SupersededById = supersededBy,
                FileHashSha256 = version.FileHashSha256,
                FileSizeBytes = version.FileSizeBytes,
                Note = version.Note
            });
        }

        if (items.Count == 0)
        {
            return 0;
        }

        string json = JsonSerializer.Serialize(items);
        bool allSucceeded = true;
        foreach (var node in enabledNodes)
        {
            try
            {
                long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                string nonce = Guid.NewGuid().ToString("N");
                var client = _clientFactory(node);
                string path = $"/api/v1/sync-{node.RouteToken}";
                string targetAuthority = client.BaseAddress is not null
                    ? (client.BaseAddress.IsDefaultPort ? client.BaseAddress.Host : $"{client.BaseAddress.Host}:{client.BaseAddress.Port}").ToLowerInvariant()
                    : "localhost";
                string signature = _signer.SignCanonicalPayloadV2("POST", path, targetAuthority, timestamp.ToString(), nonce, json);

                var request = new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
                request.Headers.Add("X-DCS-Sig-Version", "2");
                request.Headers.Add("X-DCS-Signature", signature);
                request.Headers.Add("X-DCS-Timestamp", timestamp.ToString());
                request.Headers.Add("X-DCS-Nonce", nonce);

                var response = await client.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    allSucceeded = false;
                    _logger.LogWarning("Node {NodeId} returned status code {StatusCode}", node.Id, response.StatusCode);
                }
            }
            catch (Exception ex)
            {
                allSucceeded = false;
                _logger.LogWarning(ex, "Failed to dispatch batch to node {NodeId}", node.Id);
            }
        }

        DateTime processedAt = DateTime.UtcNow;
        foreach (var msg in pendingMessages)
        {
            msg.LastAttemptAt = processedAt;
            if (allSucceeded)
            {
                msg.Status = SyncOutboxStatus.Completed;
                msg.ProcessedAt = processedAt;
                msg.LastError = null;
            }
            else
            {
                msg.Status = SyncOutboxStatus.Failed;
                msg.RetryCount++;
                int delaySeconds = Math.Min(300, (int)Math.Pow(2, Math.Min(msg.RetryCount, 10)) * 5);
                msg.NextRetryAt = processedAt.AddSeconds(delaySeconds);
                msg.LastError = "Dispatch failed to one or more nodes";
            }
        }

        return pendingMessages.Count;
    }
}
