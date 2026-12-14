using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocumentControl.Infrastructure.Sync;

/// <summary>
/// Implements "Принудительно синхронизировать БД ноды" — full idempotent resync to a Verifier edge node.
/// Sends all historical version records in batches of 500. Throughput target: &lt;200 ms per 1 000 records.
/// </summary>
public sealed class NodeSyncService : INodeSyncService
{
    private const int BatchSize = 500;

    private readonly IApplicationDbContext _db;
    private readonly IVerifierSyncClient _syncClient;
    private readonly IOptionsMonitor<VerifierNodesOptions> _nodesOptions;
    private readonly ILogger<NodeSyncService> _logger;

    public NodeSyncService(
        IApplicationDbContext db,
        IVerifierSyncClient syncClient,
        IOptionsMonitor<VerifierNodesOptions> nodesOptions,
        ILogger<NodeSyncService> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _syncClient = syncClient ?? throw new ArgumentNullException(nameof(syncClient));
        _nodesOptions = nodesOptions ?? throw new ArgumentNullException(nameof(nodesOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public Task<int> FullResyncAsync(string nodeId, CancellationToken ct = default)
        => FullResyncAsync(nodeId, progress: null, forceOverwrite: false, ct);

    /// <inheritdoc/>
    public Task<int> FullResyncAsync(
        string nodeId,
        IProgress<ResyncProgressInfo>? progress,
        CancellationToken ct = default)
        => FullResyncAsync(nodeId, progress, forceOverwrite: false, ct);

    /// <inheritdoc/>
    public async Task<int> FullResyncAsync(
        string nodeId,
        IProgress<ResyncProgressInfo>? progress,
        bool forceOverwrite,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var options = _nodesOptions.CurrentValue;
        var node = options.GetNodeById(nodeId)
            ?? throw new InvalidOperationException($"Node '{nodeId}' not found in nodes.json configuration.");

        if (!node.IsEnabled)
            throw new InvalidOperationException($"Node '{nodeId}' is disabled. Enable it before syncing.");

        _logger.LogInformation(
            "Full resync started for node '{NodeId}' ({Name}) at {BaseUrl}.",
            nodeId, node.Name, node.BaseUrl);

        int totalCount = await _db.Versions
            .AsNoTracking()
            .CountAsync(v => v.Status == VersionStatus.Actual ||
                             v.Status == VersionStatus.Obsolete ||
                             v.Status == VersionStatus.Canceled, ct);

        progress?.Report(new ResyncProgressInfo(0, totalCount));

        if (totalCount == 0)
        {
            _logger.LogInformation(
                "Full resync completed for node '{NodeId}': 0 records to push.",
                nodeId);
            return 0;
        }

        int delayMs = Math.Clamp(options.ResyncBatchDelayMs, 0, 5000);
        var packageNameCache = new Dictionary<Guid, string>();

        int lastId = 0;
        int totalSent = 0;
        int batchIndex = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var batchRecords = await _db.Versions
                .AsNoTracking()
                .Where(v => v.Id > lastId &&
                            (v.Status == VersionStatus.Actual ||
                             v.Status == VersionStatus.Obsolete ||
                             v.Status == VersionStatus.Canceled))
                .OrderBy(v => v.Id)
                .Take(BatchSize)
                .Select(v => new
                {
                    v.Id,
                    v.PackageId,
                    v.SequenceNumber,
                    v.RawSourceName,
                    v.IsFolder,
                    v.Status,
                    v.PublishedAt,
                    v.ObsoletedAt,
                    v.FileHashSha256,
                    v.FileSizeBytes,
                    v.Note
                })
                .ToListAsync(ct);

            if (batchRecords.Count == 0)
                break;

            lastId = batchRecords[^1].Id;
            batchIndex++;

            // Load only uncached package names needed for this batch
            var missingPackageIds = batchRecords
                .Select(v => v.PackageId)
                .Distinct()
                .Where(pid => !packageNameCache.ContainsKey(pid))
                .ToList();

            if (missingPackageIds.Count > 0)
            {
                var fetchedPackages = await _db.Packages
                    .AsNoTracking()
                    .Where(p => missingPackageIds.Contains(p.PackageId))
                    .Select(p => new { p.PackageId, p.Name })
                    .ToListAsync(ct);

                foreach (var p in fetchedPackages)
                    packageNameCache[p.PackageId] = p.Name;
            }

            // Compute SupersededById per batch by querying only relevant PackageIds
            var packageIdsNeedingSupersede = batchRecords
                .Where(v => v.Status == VersionStatus.Obsolete || v.Status == VersionStatus.Canceled)
                .Select(v => v.PackageId)
                .Distinct()
                .ToList();

            Dictionary<Guid, List<(int Id, int SequenceNumber)>>? supersedeLookup = null;
            if (packageIdsNeedingSupersede.Count > 0)
            {
                var candidateVersions = await _db.Versions
                    .AsNoTracking()
                    .Where(v => packageIdsNeedingSupersede.Contains(v.PackageId) &&
                                (v.Status == VersionStatus.Actual ||
                                 v.Status == VersionStatus.Obsolete ||
                                 v.Status == VersionStatus.Canceled))
                    .OrderBy(v => v.PackageId)
                    .ThenBy(v => v.SequenceNumber)
                    .Select(v => new { v.Id, v.PackageId, v.SequenceNumber })
                    .ToListAsync(ct);

                supersedeLookup = new Dictionary<Guid, List<(int Id, int SequenceNumber)>>();
                foreach (var cv in candidateVersions)
                {
                    if (!supersedeLookup.TryGetValue(cv.PackageId, out var list))
                    {
                        list = new List<(int Id, int SequenceNumber)>();
                        supersedeLookup[cv.PackageId] = list;
                    }
                    list.Add((cv.Id, cv.SequenceNumber));
                }
            }

            var items = batchRecords.Select(v =>
            {
                string packageName = packageNameCache.TryGetValue(v.PackageId, out var name)
                    ? name
                    : v.PackageId.ToString();

                int edgeStatus = v.Status switch
                {
                    VersionStatus.Actual   => 1,  // Active
                    VersionStatus.Obsolete => 2,  // Obsolete
                    VersionStatus.Canceled => 4,  // Canceled
                    _                      => 2   // fallback: Obsolete
                };

                int? supersededBy = null;
                if ((v.Status == VersionStatus.Obsolete || v.Status == VersionStatus.Canceled) &&
                    supersedeLookup != null &&
                    supersedeLookup.TryGetValue(v.PackageId, out var pkgVersions))
                {
                    supersededBy = FindSupersedingVersionId(pkgVersions, v.SequenceNumber);
                }

                return new SyncVersionItem
                {
                    Id = v.Id,
                    PackageName = packageName,
                    SequenceNumber = v.SequenceNumber,
                    RawSourceName = v.RawSourceName,
                    IsFolder = v.IsFolder,
                    Status = edgeStatus,
                    PublishedAt = v.PublishedAt,
                    ObsoletedAt = v.ObsoletedAt,
                    SupersededById = supersededBy,
                    FileHashSha256 = v.FileHashSha256,
                    FileSizeBytes = v.FileSizeBytes,
                    Note = v.Note
                };
            }).ToList();

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await _syncClient.SendBatchAsync(
                node.BaseUrl,
                node.RouteToken,
                items,
                node.EffectiveTimeoutSeconds,
                forceOverwrite,
                ct);
            sw.Stop();

            if (result.Success)
            {
                totalSent += items.Count;
                progress?.Report(new ResyncProgressInfo(totalSent, totalCount));
                _logger.LogDebug(
                    "Full resync batch {Batch}: {Count} records sent to node '{NodeId}' in {Ms} ms ({Sent}/{Total}).",
                    batchIndex, items.Count, nodeId, sw.ElapsedMilliseconds, totalSent, totalCount);
            }
            else
            {
                _logger.LogError(
                    "Full resync batch {Batch} failed for node '{NodeId}': {Error}. Aborting.",
                    batchIndex, nodeId, result.ErrorMessage);
                throw new InvalidOperationException(
                    $"Full resync batch {batchIndex} failed for node '{nodeId}': {result.ErrorMessage}");
            }

            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct);
            }
        }

        _logger.LogInformation(
            "Full resync completed for node '{NodeId}': {Total} records pushed in {Batches} batch(es).",
            nodeId, totalSent, batchIndex);

        return totalSent;
    }

    private static int? FindSupersedingVersionId(List<(int Id, int SequenceNumber)> sortedVersions, int sequenceNumber)
    {
        int lo = 0;
        int hi = sortedVersions.Count - 1;
        int? result = null;

        while (lo <= hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (sortedVersions[mid].SequenceNumber > sequenceNumber)
            {
                result = sortedVersions[mid].Id;
                hi = mid - 1;
            }
            else
            {
                lo = mid + 1;
            }
        }

        return result;
    }
}
