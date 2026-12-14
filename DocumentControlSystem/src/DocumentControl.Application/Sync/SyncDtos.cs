namespace DocumentControl.Application.Sync;

/// <summary>
/// A single drawing version record sent to the Verifier edge node.
/// Mirrors SyncVersionItemDto on the Verifier side with full schema support.
/// </summary>
public sealed class SyncVersionItem
{
    public int Id { get; set; }
    public string PackageName { get; set; } = string.Empty;
    public int SequenceNumber { get; set; }
    public string RawSourceName { get; set; } = string.Empty;
    public bool IsFolder { get; set; }
    public int Status { get; set; } // 1 = Actual, 2 = Obsolete, 4 = Canceled
    public DateTime PublishedAt { get; set; }
    public DateTime? ObsoletedAt { get; set; }
    public int? SupersededById { get; set; }
    public string? FileHashSha256 { get; set; }
    public long? FileSizeBytes { get; set; }
    public string? Note { get; set; }

    // Backward-compatible properties:
    public int VersionId => Id;
    public string DrawingId => $"{PackageName}/{Id:D6}";
    public long TimestampUtc => ((DateTimeOffset)PublishedAt).ToUnixTimeSeconds();

    public SyncVersionItem() { }

    public SyncVersionItem(
        int id,
        string packageName,
        int sequenceNumber,
        string rawSourceName,
        bool isFolder,
        int status,
        DateTime publishedAt,
        DateTime? obsoletedAt = null,
        int? supersededById = null,
        string? fileHashSha256 = null,
        long? fileSizeBytes = null,
        string? note = null)
    {
        Id = id;
        PackageName = packageName;
        SequenceNumber = sequenceNumber;
        RawSourceName = rawSourceName;
        IsFolder = isFolder;
        Status = status;
        PublishedAt = publishedAt;
        ObsoletedAt = obsoletedAt;
        SupersededById = supersededById;
        FileHashSha256 = fileHashSha256;
        FileSizeBytes = fileSizeBytes;
        Note = note;
    }

    public SyncVersionItem(
        int versionId,
        string drawingId,
        int status,
        long timestampUtc)
    {
        Id = versionId;
        int slashIdx = drawingId.IndexOf('/');
        PackageName = slashIdx > 0 ? drawingId.Substring(0, slashIdx) : "Package";
        SequenceNumber = 1;
        RawSourceName = $"{drawingId}.pdf";
        IsFolder = false;
        Status = status;
        PublishedAt = DateTimeOffset.FromUnixTimeSeconds(timestampUtc > 0 ? timestampUtc : DateTimeOffset.UtcNow.ToUnixTimeSeconds()).UtcDateTime;
    }
}

/// <summary>
/// Outbox entry status values.
/// </summary>
public enum OutboxEntryStatus
{
    Pending = 0,
    Sent = 1,
    Failed = 2
}

/// <summary>
/// An outbox entry for a pending synchronization batch.
/// </summary>
public sealed class SyncOutboxEntry
{
    public long Id { get; init; }
    public string NodeId { get; init; } = string.Empty;
    public string PayloadJson { get; init; } = string.Empty;
    public int AttemptCount { get; set; }
    public OutboxEntryStatus Status { get; set; }
    public DateTime CreatedAt { get; init; }
    public DateTime? LastAttemptAt { get; set; }
    public string? LastError { get; set; }
    public DateTime? NextRetryAt { get; set; }
}

/// <summary>
/// Batch synchronization request payload sent to Verifier Sync v2 endpoint.
/// </summary>
public sealed class SyncBatchRequest
{
    public List<SyncVersionItem> Versions { get; set; } = new();
    public bool ForceOverwrite { get; set; }
}

/// <summary>
/// Result of dispatching a sync batch to a Verifier node.
/// </summary>
public sealed record SyncDispatchResult(bool Success, string? ErrorMessage = null, int? HttpStatusCode = null);
