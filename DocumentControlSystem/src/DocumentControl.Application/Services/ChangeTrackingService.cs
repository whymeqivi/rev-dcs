namespace DocumentControl.Application.Services;
using System.Collections.Concurrent;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using Microsoft.Extensions.Options;

/// <summary>
/// Thread-safe in-memory ring buffer for file system change events.
/// Singleton lifetime.
/// </summary>
public sealed class ChangeTrackingService : IChangeTrackingService
{
    private readonly ConcurrentQueue<FileChangeEvent> _buffer = new();
    private volatile int _maxSize;

    public ChangeTrackingService(IOptions<FileMonitorOptions> options)
    {
        _maxSize = options.Value.BufferSize;
    }

    /// <summary>Called by IFileSystemMonitor when a change is detected.</summary>
    public void OnFileChanged(string changeType, string fullPath, string? oldFullPath)
    {
        _buffer.Enqueue(new FileChangeEvent(changeType, fullPath, oldFullPath, DateTimeOffset.UtcNow));
        TrimBuffer();
    }

    public IReadOnlyList<FileChangeEvent> GetRecentChanges()
        => _buffer.OrderByDescending(c => c.DetectedAt).ToList();

    public void UpdateBufferSize(int newSize)
    {
        if (newSize <= 0) return;
        _maxSize = newSize;
        TrimBuffer();
    }

    private void TrimBuffer()
    {
        while (_buffer.Count > _maxSize)
            _buffer.TryDequeue(out _);
    }
}
