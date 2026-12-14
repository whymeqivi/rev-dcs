namespace DocumentControl.Application.Interfaces;

/// <summary>
/// Status of connectivity to the watched storage (UNC share or local filesystem).
/// </summary>
public enum StorageConnectionStatus
{
    Stopped,
    Connecting,
    Connected,
    Disconnected
}

/// <summary>
/// Event arguments for changes in storage connectivity.
/// </summary>
public sealed class StorageStatusChangedEventArgs : EventArgs
{
    public StorageConnectionStatus Status { get; }
    public string WatchPath { get; }
    public string? ErrorMessage { get; }

    public StorageStatusChangedEventArgs(StorageConnectionStatus status, string watchPath, string? errorMessage = null)
    {
        Status = status;
        WatchPath = watchPath;
        ErrorMessage = errorMessage;
    }
}

/// <summary>
/// Monitored filesystem service contract.
/// </summary>
public interface IFileSystemMonitorService : IDisposable
{
    bool IsRunning { get; }
    StorageConnectionStatus ConnectionStatus { get; }
    string WatchPath { get; }
    string? LastErrorMessage { get; }

    event EventHandler<StorageStatusChangedEventArgs>? StatusChanged;
    event Action<FileChangeEvent>? FileDetected;

    void Start();
    void Stop();
}
