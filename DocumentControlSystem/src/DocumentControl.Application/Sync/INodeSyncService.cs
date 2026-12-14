namespace DocumentControl.Application.Sync;

/// <summary>
/// Progress snapshot reported by <see cref="INodeSyncService"/> after each batch.
/// </summary>
/// <param name="ProcessedCount">Total number of version records sent so far.</param>
/// <param name="TotalCount">Total number of version records scheduled for resync.</param>
public sealed record ResyncProgressInfo(int ProcessedCount, int TotalCount);

/// <summary>
/// Administrative service for full node synchronization ("Принудительно синхронизировать БД ноды").
/// </summary>
public interface INodeSyncService
{
    /// <summary>
    /// Performs a full idempotent synchronization of all historical version records to the target node.
    /// Sends in batches of 500 records. Throughput target: &lt;200 ms per 1 000 records.
    /// </summary>
    /// <param name="nodeId">Target node ID as configured in nodes.json.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Number of records successfully pushed.</returns>
    Task<int> FullResyncAsync(string nodeId, CancellationToken ct = default);

    /// <summary>
    /// Performs a full idempotent synchronization of all historical version records to the target node,
    /// reporting batch progress via <paramref name="progress"/>.
    /// </summary>
    /// <param name="nodeId">Target node ID as configured in nodes.json.</param>
    /// <param name="progress">Optional progress callback invoked after each batch.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Number of records successfully pushed.</returns>
    Task<int> FullResyncAsync(
        string nodeId,
        IProgress<ResyncProgressInfo>? progress,
        CancellationToken ct = default);

    /// <summary>
    /// Performs a full idempotent synchronization of all historical version records to the target node,
    /// optionally forcing overwrite of terminal Canceled records (administrator full resync).
    /// </summary>
    Task<int> FullResyncAsync(
        string nodeId,
        IProgress<ResyncProgressInfo>? progress,
        bool forceOverwrite,
        CancellationToken ct = default)
        => FullResyncAsync(nodeId, progress, ct);
}
