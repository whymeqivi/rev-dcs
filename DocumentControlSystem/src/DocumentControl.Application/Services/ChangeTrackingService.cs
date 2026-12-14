namespace DocumentControl.Application.Services;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using Microsoft.Extensions.Options;

/// <summary>
/// Thread-safe ring buffer for file system change events with lightweight JSON persistence
/// so monitoring history survives service restarts and temporary network/SMB reconnects.
/// Singleton lifetime.
/// </summary>
public sealed class ChangeTrackingService : IChangeTrackingService
{
    private readonly ConcurrentQueue<FileChangeEvent> _buffer = new();
    private readonly object _persistLock = new();
    private readonly string? _persistFilePath;
    private readonly IOptionsMonitor<FileMonitorOptions> _optionsMonitor;
    private volatile int _overrideMaxSize;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    public ChangeTrackingService(IOptionsMonitor<FileMonitorOptions> options)
    {
        _optionsMonitor = options ?? throw new ArgumentNullException(nameof(options));
        _persistFilePath = ResolvePersistPath();
        LoadPersistedEvents();
    }

    private int MaxSize
    {
        get
        {
            int ov = _overrideMaxSize;
            if (ov > 0)
                return ov;
            int configured = _optionsMonitor.CurrentValue.BufferSize;
            return configured > 0 ? configured : 100;
        }
    }

    /// <summary>Called by IFileSystemMonitor when a change is detected.</summary>
    public void OnFileChanged(string changeType, string fullPath, string? oldFullPath)
    {
        _buffer.Enqueue(new FileChangeEvent(changeType, fullPath, oldFullPath, DateTimeOffset.UtcNow));
        TrimBuffer();
        PersistEventsSafe();
    }

    public IReadOnlyList<FileChangeEvent> GetRecentChanges()
        => _buffer.OrderByDescending(c => c.DetectedAt).ToList();

    public void UpdateBufferSize(int newSize)
    {
        if (newSize <= 0) return;
        _overrideMaxSize = newSize;
        TrimBuffer();
        PersistEventsSafe();
    }

    private void TrimBuffer()
    {
        int limit = MaxSize;
        while (_buffer.Count > limit)
            _buffer.TryDequeue(out _);
    }

    private static string? ResolvePersistPath()
    {
        try
        {
            string baseRoot = AppPathResolver.GetSharedBaseRoot();
            string dataDir = Path.Combine(baseRoot, "data");
            if (!Directory.Exists(dataDir))
                Directory.CreateDirectory(dataDir);
            return Path.Combine(dataDir, "monitor_events.json");
        }
        catch
        {
            return null;
        }
    }

    private void LoadPersistedEvents()
    {
        if (string.IsNullOrEmpty(_persistFilePath) || !File.Exists(_persistFilePath))
            return;

        try
        {
            string json = File.ReadAllText(_persistFilePath, Encoding.UTF8);
            var items = JsonSerializer.Deserialize<List<FileChangeEvent>>(json, JsonOptions);
            if (items is null || items.Count == 0)
                return;

            foreach (var item in items.OrderBy(i => i.DetectedAt))
            {
                _buffer.Enqueue(item);
            }
            TrimBuffer();
        }
        catch
        {
            // Ignore corrupted/partial state file on startup
        }
    }

    private void PersistEventsSafe()
    {
        if (string.IsNullOrEmpty(_persistFilePath))
            return;

        try
        {
            var snapshot = _buffer.ToArray();
            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            lock (_persistLock)
            {
                string tmp = _persistFilePath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                File.Move(tmp, _persistFilePath, overwrite: true);
            }
        }
        catch
        {
            // Non-critical: in-memory buffer continues working even if disk is temporarily read-only
        }
    }
}
