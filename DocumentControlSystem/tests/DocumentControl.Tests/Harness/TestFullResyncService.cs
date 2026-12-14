using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DocumentControl.Application.Security;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Verifier.Api;
using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Harness;

public sealed class TestFullResyncService
{
    private readonly IEd25519Signer _signer;
    private readonly IOptionsMonitor<VerifierNodesOptions> _nodesOptions;
    private readonly Func<VerifierNodeConfig, HttpClient> _clientFactory;
    private readonly List<DocumentPackage> _packages;
    private readonly List<DocumentVersion> _versions;

    public TestFullResyncService(
        IEd25519Signer signer,
        IOptionsMonitor<VerifierNodesOptions> nodesOptions,
        Func<VerifierNodeConfig, HttpClient> clientFactory,
        List<DocumentPackage> packages,
        List<DocumentVersion> versions)
    {
        _signer = signer;
        _nodesOptions = nodesOptions;
        _clientFactory = clientFactory;
        _packages = packages;
        _versions = versions;
    }

    public async Task<FullResyncResult> SyncNodeAsync(string nodeId, CancellationToken ct = default)
    {
        var node = _nodesOptions.CurrentValue.VerifierNodes.FirstOrDefault(n => n.Id == nodeId);
        if (node == null)
        {
            return new FullResyncResult
            {
                Success = false,
                ErrorMessage = $"Node '{nodeId}' not found in configuration"
            };
        }

        var packageDict = _packages.ToDictionary(p => p.PackageId, p => p.Name);

        // Historical query: Status == Actual || Status == Obsolete
        var eligibleVersions = _versions
            .Where(v => v.Status == VersionStatus.Actual || v.Status == VersionStatus.Obsolete)
            .OrderBy(v => v.PackageId)
            .ThenBy(v => v.SequenceNumber)
            .ToList();

        if (eligibleVersions.Count == 0)
        {
            return new FullResyncResult
            {
                Success = true,
                TotalRecords = 0,
                Batches = 0,
                ElapsedMilliseconds = 0
            };
        }

        // Project and sanitize
        var items = new List<SyncVersionItemDto>(eligibleVersions.Count);
        foreach (var v in eligibleVersions)
        {
            string pkgName = packageDict.TryGetValue(v.PackageId, out var name) ? name : "Unknown";

            int? supersededBy = null;
            if (v.Status == VersionStatus.Obsolete)
            {
                var newer = _versions
                    .Where(n => n.PackageId == v.PackageId && n.SequenceNumber > v.SequenceNumber && n.Status != VersionStatus.Error)
                    .OrderBy(n => n.SequenceNumber)
                    .FirstOrDefault();
                supersededBy = newer?.Id;
            }

            items.Add(new SyncVersionItemDto
            {
                Id = v.Id,
                PackageName = pkgName,
                SequenceNumber = v.SequenceNumber,
                RawSourceName = v.RawSourceName,
                IsFolder = v.IsFolder,
                Status = (int)v.Status,
                PublishedAt = v.PublishedAt,
                ObsoletedAt = v.ObsoletedAt,
                SupersededById = supersededBy,
                FileHashSha256 = v.FileHashSha256,
                FileSizeBytes = v.FileSizeBytes,
                Note = v.Note
            });
        }

        var client = _clientFactory(node);
        string path = $"/api/v1/sync-{node.RouteToken}";

        var chunks = items.Chunk(500).ToList();
        int batchesSent = 0;

        var sw = Stopwatch.StartNew();

        foreach (var chunk in chunks)
        {
            string json = JsonSerializer.Serialize(chunk);
            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string nonce = Guid.NewGuid().ToString("N");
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
                sw.Stop();
                return new FullResyncResult
                {
                    Success = false,
                    TotalRecords = items.Count,
                    Batches = batchesSent,
                    ElapsedMilliseconds = sw.ElapsedMilliseconds,
                    ErrorMessage = $"HTTP {(int)response.StatusCode} from node {nodeId}"
                };
            }

            batchesSent++;
        }

        sw.Stop();

        return new FullResyncResult
        {
            Success = true,
            TotalRecords = items.Count,
            Batches = batchesSent,
            ElapsedMilliseconds = sw.ElapsedMilliseconds
        };
    }
}
