namespace DocumentControl.Application.Interfaces;

/// <summary>
/// Provides read-only health and heartbeat status of the background Worker process.
/// </summary>
public interface IWorkerStatusService
{
    /// <summary>True if the worker process has emitted a heartbeat within the tolerance window (8s).</summary>
    bool IsWorkerAlive { get; }

    /// <summary>Timestamp of the most recent heartbeat, or null if no heartbeat was ever recorded.</summary>
    DateTime? LastHeartbeatUtc { get; }

    /// <summary>Number of packages currently stuck in InQueue state while the worker is dead.</summary>
    int StuckQueueCount { get; }
}
