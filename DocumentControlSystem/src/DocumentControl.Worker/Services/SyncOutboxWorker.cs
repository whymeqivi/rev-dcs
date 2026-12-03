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

    // Polling interval when outbox is empty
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

        // Ensure table exists before processing
        await _outboxService.EnsureTableAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var pending = await _outboxService.GetPendingAsync(BatchFetchLimit, stoppingToken);

                if (pending.Count == 0)
                {
                    await DelayAsync(IdleDelay, stoppingToken);
                    continue;
                }

                _logger.LogDebug("SyncOutboxWorker: processing {Count} pending entries.", pending.Count);

                foreach (var entry in pending)
                {
                    if (stoppingToken.IsCancellationRequested) break;
                    await ProcessEntryAsync(entry, stoppingToken);
                }

                // If we fetched a full page, loop immediately (more may be pending)
                if (pending.Count < BatchFetchLimit)
                    await DelayAsync(BusyDelay, stoppingToken);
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

    private async Task ProcessEntryAsync(SyncOutboxEntry entry, CancellationToken ct)
    {
        // Resolve node config (hot-reloadable via IOptionsMonitor)
        var options = _nodesOptions.CurrentValue;
        var node = options.GetNodeById(entry.NodeId);

        if (node is null)
        {
            _logger.LogWarning(
                "SyncOutboxWorker: node '{NodeId}' not found in configuration. Entry {Id} skipped.",
                entry.NodeId, entry.Id);
            await _outboxService.RecordFailureAsync(entry.Id, $"Node '{entry.NodeId}' not configured.", MaxRetries, ct);
            return;
        }

        if (!node.IsEnabled)
        {
            _logger.LogDebug(
                "SyncOutboxWorker: node '{NodeId}' is disabled. Entry {Id} skipped this cycle.",
                entry.NodeId, entry.Id);
            return;
        }

        // Deserialize payload
        List<SyncVersionItem>? items;
        try
        {
            items = JsonSerializer.Deserialize<List<SyncVersionItem>>(entry.PayloadJson, JsonOpts);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "SyncOutboxWorker: failed to deserialize payload for entry {Id}.", entry.Id);
            await _outboxService.RecordFailureAsync(entry.Id, $"Payload deserialization error: {ex.Message}", MaxRetries, ct);
            return;
        }

        if (items is null || items.Count == 0)
        {
            _logger.LogWarning("SyncOutboxWorker: entry {Id} has empty payload. Marking sent.", entry.Id);
            await _outboxService.MarkSentAsync(entry.Id, ct);
            return;
        }

        // Dispatch
        var result = await _syncClient.SendBatchAsync(
            node.BaseUrl,
            node.RouteToken,
            items,
            node.EffectiveTimeoutSeconds,
            ct);

        if (result.Success)
        {
            _logger.LogInformation(
                "SyncOutboxWorker: entry {Id} → node '{NodeId}' dispatched ({Count} items).",
                entry.Id, entry.NodeId, items.Count);
            await _outboxService.MarkSentAsync(entry.Id, ct);
        }
        else
        {
            _logger.LogWarning(
                "SyncOutboxWorker: entry {Id} → node '{NodeId}' failed (attempt {Attempt}): {Error}",
                entry.Id, entry.NodeId, entry.AttemptCount + 1, result.ErrorMessage);
            await _outboxService.RecordFailureAsync(entry.Id, result.ErrorMessage ?? "Unknown error", MaxRetries, ct);
        }
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); }
        catch (OperationCanceledException) { /* expected on shutdown */ }
    }
}
