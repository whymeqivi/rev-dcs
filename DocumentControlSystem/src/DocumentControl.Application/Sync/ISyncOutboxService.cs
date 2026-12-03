namespace DocumentControl.Application.Sync;

/// <summary>
/// Manages the synchronization outbox: queuing, claiming, and committing outbox entries.
/// </summary>
public interface ISyncOutboxService
{
    /// <summary>
    /// Enqueues a batch of version items for delivery to the specified node.
    /// </summary>
    Task EnqueueAsync(string nodeId, IReadOnlyList<SyncVersionItem> items, CancellationToken ct = default);

    /// <summary>
    /// Returns up to <paramref name="limit"/> pending outbox entries for processing.
    /// </summary>
    Task<IReadOnlyList<SyncOutboxEntry>> GetPendingAsync(int limit = 50, CancellationToken ct = default);

    /// <summary>
    /// Marks an outbox entry as successfully sent.
    /// </summary>
    Task MarkSentAsync(long entryId, CancellationToken ct = default);

    /// <summary>
    /// Records a failed attempt for an outbox entry. If max retries exceeded, marks as Failed.
    /// </summary>
    Task RecordFailureAsync(long entryId, string error, int maxRetries = 5, CancellationToken ct = default);

    /// <summary>
    /// Ensures the SyncOutbox table exists in the database.
    /// </summary>
    Task EnsureTableAsync(CancellationToken ct = default);
}
