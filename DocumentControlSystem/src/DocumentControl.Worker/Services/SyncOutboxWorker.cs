using System.Text.Json;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Sync;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocumentControl.Worker.Services;

/// <summary>
/// Background service that processes queued outbox batches and dispatches them to Verifier edge nodes.
/// Runs inside DocumentControl.Worker process as a hosted BackgroundService.
/// </summary>
public sealed class SyncOutboxWorker : BackgroundService
{
    private readonly ISyncOutboxService _outboxService;
    private readonly IVerifierSyncClient _syncClient;
    private readonly IOptionsMonitor<VerifierNodesOptions> _nodesOptions;
    private readonly ILogger<SyncOutboxWorker> _logger;

    // Polling interval when outbox is empty or 0 entries were dispatched
    private static readonly TimeSpan IdleDelay = TimeSpan.FromSeconds(5);
    // Short interval when items were processed (more may be pending)
    private static readonly TimeSpan BusyDelay = TimeSpan.FromMilliseconds(200);
    private const int BatchFetchLimit = 50;
    private const int MaxRetries = 5;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public SyncOutboxWorker(
        ISyncOutboxService outboxService,
        IVerifierSyncClient syncClient,
        IOptionsMonitor<VerifierNodesOptions> nodesOptions,
        ILogger<SyncOutboxWorker> logger)
    {
        _outboxService = outboxService ?? throw new ArgumentNullException(nameof(outboxService));
        _syncClient = syncClient ?? throw new ArgumentNullException(nameof(syncClient));
        _nodesOptions = nodesOptions ?? throw new ArgumentNullException(nameof(nodesOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SyncOutboxWorker started.");

        // Ensure table/columns/indexes exist before entering dispatch loop
        await _outboxService.EnsureTableAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var (fetchedCount, dispatchedCount) = await DispatchBatchOnceAsync(stoppingToken);

                if (dispatchedCount == 0)
                {
                    await DelayAsync(IdleDelay, stoppingToken);
                }
                else if (fetchedCount < BatchFetchLimit)
                {
                    await DelayAsync(BusyDelay, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SyncOutboxWorker: unhandled exception in dispatch loop.");
                await DelayAsync(IdleDelay, stoppingToken);
            }
        }

        _logger.LogInformation("SyncOutboxWorker stopped.");
    }

    public async Task<(int FetchedCount, int DispatchedCount)> DispatchBatchOnceAsync(CancellationToken ct)
    {
        var activeNodes = _nodesOptions.CurrentValue.GetActiveNodes().ToList();
        if (activeNodes.Count == 0)
            return (0, 0);

        var enabledNodeIds = activeNodes.Select(n => n.Id).ToArray();
        var pending = await _outboxService.GetPendingAsync(enabledNodeIds, DateTime.UtcNow, BatchFetchLimit, ct);

        if (pending.Count == 0)
            return (0, 0);

        _logger.LogDebug("SyncOutboxWorker: processing {Count} pending entries across enabled nodes.", pending.Count);

        var nodeMap = activeNodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);
        var nodeGroups = pending
            .GroupBy(e => e.NodeId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Обрабатываем разные ноды параллельно, сохраняя строгий порядок ORDER BY Id внутри каждой ноды
        var tasks = nodeGroups.Select(g =>
            ProcessNodeGroupAsync(g.Key, g.OrderBy(e => e.Id).ToList(), nodeMap, ct));

        int[] counts = await Task.WhenAll(tasks);
        return (pending.Count, counts.Sum());
    }

    private async Task<int> ProcessNodeGroupAsync(
        string nodeId,
        List<SyncOutboxEntry> entries,
        Dictionary<string, VerifierNodeConfig> nodeMap,
        CancellationToken ct)
    {
        int dispatched = 0;

        if (!nodeMap.TryGetValue(nodeId, out var node) || !node.IsEnabled)
            return 0;

        foreach (var entry in entries)
        {
            if (ct.IsCancellationRequested)
                break;

            List<SyncVersionItem>? items;
            try
            {
                items = JsonSerializer.Deserialize<List<SyncVersionItem>>(entry.PayloadJson, JsonOpts);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SyncOutboxWorker: failed to deserialize payload for entry {Id}.", entry.Id);
                await _outboxService.RecordFailureAsync(entry.Id, $"Payload deserialization error: {ex.Message}", MaxRetries, ct);
                continue;
            }

            if (items is null || items.Count == 0)
            {
                _logger.LogWarning("SyncOutboxWorker: entry {Id} has empty payload. Marking sent.", entry.Id);
                await _outboxService.MarkSentAsync(entry.Id, ct);
                dispatched++;
                continue;
            }

            SyncDispatchResult result;
            try
            {
                result = await _syncClient.SendBatchAsync(
                    node.BaseUrl,
                    node.RouteToken,
                    items,
                    node.EffectiveTimeoutSeconds,
                    ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "SyncOutboxWorker: unexpected dispatch error for entry {Id} → node '{NodeId}'.", entry.Id, entry.NodeId);
                result = new SyncDispatchResult(false, ex.Message);
            }

            if (result.Success)
            {
                _logger.LogInformation(
                    "SyncOutboxWorker: entry {Id} → node '{NodeId}' dispatched ({Count} items).",
                    entry.Id, entry.NodeId, items.Count);
                await _outboxService.MarkSentAsync(entry.Id, ct);
                dispatched++;
            }
            else
            {
                _logger.LogWarning(
                    "SyncOutboxWorker: entry {Id} → node '{NodeId}' failed (attempt {Attempt}): {Error}",
                    entry.Id, entry.NodeId, entry.AttemptCount + 1, result.ErrorMessage);
                await _outboxService.RecordFailureAsync(entry.Id, result.ErrorMessage ?? "Unknown error", MaxRetries, ct);
                // Сохраняем строгий порядок доставки внутри ноды: не отправляем последующие записи в этом цикле
                break;
            }
        }

        return dispatched;
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); }
        catch (OperationCanceledException) { /* expected on shutdown */ }
    }
}
