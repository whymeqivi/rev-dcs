namespace DocumentControl.Tests.Harness;

public enum SyncOutboxStatus
{
    Pending = 0,
    InProgress = 1,
    Completed = 2,
    Failed = 3
}

public sealed class SyncOutboxMessage
{
    public long Id { get; set; }
    public int VersionId { get; set; }
    public int EventType { get; set; }
    public SyncOutboxStatus Status { get; set; } = SyncOutboxStatus.Pending;
    public int RetryCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? LastAttemptAt { get; set; }
    public DateTime? NextRetryAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    public string? LastError { get; set; }
    public string? TargetNodeId { get; set; }
}

public sealed class FullResyncResult
{
    public bool Success { get; set; } = true;
    public int TotalRecords { get; set; }
    public int Batches { get; set; }
    public long ElapsedMilliseconds { get; set; }
    public string? ErrorMessage { get; set; }
}
