using System.Data.Common;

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
    /// Enqueues a batch of version items using an existing open connection and active transaction
    /// so domain changes and outbox rows commit atomically.
    /// </summary>
    Task EnqueueAsync(
        string nodeId,
        IReadOnlyList<SyncVersionItem> items,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken ct = default);

    /// <summary>
    /// Returns up to <paramref name="limit"/> pending outbox entries ready for processing.
    /// </summary>
    Task<IReadOnlyList<SyncOutboxEntry>> GetPendingAsync(int limit = 50, CancellationToken ct = default);

    /// <summary>
    /// Returns up to <paramref name="limit"/> pending outbox entries for enabled nodes whose NextRetryAt is due.
    /// </summary>
    Task<IReadOnlyList<SyncOutboxEntry>> GetPendingAsync(
        IReadOnlyCollection<string> enabledNodeIds,
        DateTime utcNow,
        int limit = 50,
        CancellationToken ct = default);

    /// <summary>
    /// Marks an outbox entry as successfully sent.
    /// </summary>
    Task MarkSentAsync(long entryId, CancellationToken ct = default);

    /// <summary>
    /// Records a failed attempt for an outbox entry. Applies exponential backoff or marks Failed after maxRetries.
    /// </summary>
    Task RecordFailureAsync(long entryId, string error, int maxRetries = 5, CancellationToken ct = default);

    /// <summary>
    /// Ensures the SyncOutbox table, columns, and indexes exist in the database.
    /// </summary>
    Task EnsureTableAsync(CancellationToken ct = default);

    /// <summary>
    /// Deletes expired Sent and Failed outbox entries in batches of 1000 rows.
    /// </summary>
    Task<(int SentDeleted, int FailedDeleted)> CleanupOldEntriesAsync(
        int sentRetentionDays,
        int failedRetentionDays,
        CancellationToken ct = default);
}
