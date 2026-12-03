namespace DocumentControl.Infrastructure.FileSystem;
using System.Collections.Concurrent;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Wraps FileSystemWatcher with asynchronous non-blocking connection, auto-recovery,
/// and a sliding quiet-window (debounce) ensuring files are completely transferred and quiet before surfacing.
/// </summary>
public sealed class FileSystemMonitorService : IFileSystemMonitorService
{
    private readonly string _watchPath;
    private readonly string _outputRoot;
    private readonly int _quietPeriodSeconds;
    private readonly ChangeTrackingService _tracker;
    private readonly ILogger<FileSystemMonitorService> _logger;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ConcurrentDictionary<string, PendingFileSettling> _pendingFiles =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private sealed class PendingFileSettling
    {
        public string ChangeType { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public string? OldFullPath { get; set; }
        public DateTime LastSeenUtc { get; set; }
        public CancellationTokenSource Cts { get; } = new();

        public void Cancel()
        {
            try { Cts.Cancel(); Cts.Dispose(); } catch { }
        }
    }

    private FileSystemWatcher? _watcher;
    private bool _isDisposed;
    private bool _isRecovering;
    private readonly object _lock = new();

    public FileSystemMonitorService(
        IOptions<FileMonitorOptions> options,
        IOptions<StorageOptions> storageOptions,
        ChangeTrackingService tracker,
        ILogger<FileSystemMonitorService> logger)
    {
        _watchPath = options.Value.WatchPath;
        _outputRoot = storageOptions.Value.OutputRoot?.Trim() ?? string.Empty;
        _quietPeriodSeconds = options.Value.QuietPeriodSeconds > 0 ? options.Value.QuietPeriodSeconds : 3;
        _tracker = tracker;
        _logger = logger;
    }

    public bool IsRunning { get; private set; }
    public StorageConnectionStatus ConnectionStatus { get; private set; } = StorageConnectionStatus.Stopped;
    public string WatchPath => _watchPath;
    public string? LastErrorMessage { get; private set; }

    public event EventHandler<StorageStatusChangedEventArgs>? StatusChanged;
    public event Action<FileChangeEvent>? FileDetected;

    public void Start()
    {
        if (string.IsNullOrWhiteSpace(_watchPath))
        {
            _logger.LogWarning("File monitor watch path is not configured. Monitoring disabled.");
            lock (_lock)
            {
                ConnectionStatus = StorageConnectionStatus.Stopped;
            }
            return;
        }

        lock (_lock)
        {
            if (IsRunning || _isDisposed) return;
            ConnectionStatus = StorageConnectionStatus.Connecting;
        }

        _logger.LogInformation("File monitor initiating connection for path {WatchPath}...", _watchPath);
        NotifyStatusChanged(StorageConnectionStatus.Connecting, null);

        // Offload connectivity probe to background task so application startup never hangs
        // on unreachable network UNC paths (which block for 25-45 seconds in Windows SMB).
        _ = Task.Run(async () => await TryConnectOrRecoverAsync());
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
            }
            IsRunning = false;
            ConnectionStatus = StorageConnectionStatus.Stopped;
        }

        NotifyStatusChanged(StorageConnectionStatus.Stopped, null);
    }

    private async Task TryConnectOrRecoverAsync()
    {
        try
        {
            if (!Directory.Exists(_watchPath))
            {
                _logger.LogWarning("Watch path does not exist or host is unreachable: {WatchPath}. Starting recovery.", _watchPath);
                OnConnectionFailed("Сетевой путь недоступен или удаленный узел выключен.");
                StartRecovery();
                return;
            }

            lock (_lock)
            {
                InitWatcher();
                IsRunning = true;
                ConnectionStatus = StorageConnectionStatus.Connected;
                LastErrorMessage = null;
                _isRecovering = false;
            }

            _logger.LogInformation("File monitor started successfully. WatchPath={WatchPath}", _watchPath);
            NotifyStatusChanged(StorageConnectionStatus.Connected, null);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Initial connection to watch path failed: {WatchPath}. Reason: {Reason}", _watchPath, ex.Message);
            _logger.LogDebug(ex, "Initial connection exception details for {WatchPath}", _watchPath);
            OnConnectionFailed(ex.Message);
            StartRecovery();
        }
    }

    private void InitWatcher()
    {
        _watcher?.Dispose();

        _watcher = new FileSystemWatcher(_watchPath)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName
                         | NotifyFilters.DirectoryName
                         | NotifyFilters.LastWrite,
            InternalBufferSize = 64 * 1024,
            EnableRaisingEvents = true
        };

        _watcher.Created += (_, e) => Raise("Created", e.FullPath, null);
        _watcher.Changed += (_, e) => Raise("Changed", e.FullPath, null);
        _watcher.Deleted += (_, e) => Raise("Deleted", e.FullPath, null);
        _watcher.Renamed += (_, e) => Raise("Renamed", e.FullPath, e.OldFullPath);
        _watcher.Error += OnWatcherError;
    }

    private void Raise(string type, string path, string? oldPath)
    {
        if (ShouldIgnore(path) && (oldPath is null || ShouldIgnore(oldPath)))
        {
            return;
        }

        if (type == "Deleted")
        {
            if (_pendingFiles.TryRemove(path, out var pending))
            {
                pending.Cancel();
            }
            _tracker.OnFileChanged("Deleted", path, oldPath);
            return;
        }

        if (type == "Renamed")
        {
            if (!string.IsNullOrEmpty(oldPath) && _pendingFiles.TryRemove(oldPath, out var pendingOld))
            {
                pendingOld.Cancel();
            }

            if (Directory.Exists(path))
            {
                _tracker.OnFileChanged("Renamed", path, oldPath);
                return;
            }

            EnqueueOrUpdateSettling("Renamed", path, oldPath);
            return;
        }

        // type == "Created" или "Changed"
        if (Directory.Exists(path))
        {
            _tracker.OnFileChanged(type, path, oldPath);
            return;
        }

        EnqueueOrUpdateSettling(type, path, oldPath);
    }

    private void EnqueueOrUpdateSettling(string type, string path, string? oldPath)
    {
        var now = DateTime.UtcNow;
        _pendingFiles.AddOrUpdate(path,
            addValueFactory: p =>
            {
                var item = new PendingFileSettling
                {
                    ChangeType = type,
                    FullPath = p,
                    OldFullPath = oldPath,
                    LastSeenUtc = now
                };
                _ = Task.Run(() => AwaitSettledAndPublishAsync(item));
                return item;
            },
            updateValueFactory: (p, existing) =>
            {
                existing.LastSeenUtc = now;
                if (existing.ChangeType != "Created" && type == "Created")
                    existing.ChangeType = "Created";
                return existing;
            });
    }

    private async Task AwaitSettledAndPublishAsync(PendingFileSettling item)
    {
        var ct = item.Cts.Token;
        while (!ct.IsCancellationRequested && !_isDisposed)
        {
            var timeSinceLastEvent = DateTime.UtcNow - item.LastSeenUtc;
            var quietDuration = TimeSpan.FromSeconds(_quietPeriodSeconds);

            if (timeSinceLastEvent < quietDuration)
            {
                var delay = quietDuration - timeSinceLastEvent + TimeSpan.FromMilliseconds(100);
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            // Проверяем: существует ли файл?
            if (!File.Exists(item.FullPath))
            {
                _pendingFiles.TryRemove(item.FullPath, out _);
                return;
            }

            // Проверяем дату последней модификации на файловой системе
            try
            {
                var lastWriteUtc = File.GetLastWriteTimeUtc(item.FullPath);
                var timeSinceFsWrite = DateTime.UtcNow - lastWriteUtc;
                if (timeSinceFsWrite < quietDuration)
                {
                    var delay = quietDuration - timeSinceFsWrite + TimeSpan.FromMilliseconds(100);
                    try { await Task.Delay(delay, ct); }
                    catch (OperationCanceledException) { return; }
                    continue;
                }
            }
            catch
            {
                try { await Task.Delay(1000, ct); } catch { return; }
                continue;
            }

            // Проверяем, не заблокирован ли файл процессом записи/передачи
            if (IsFileLocked(item.FullPath))
            {
                _logger.LogDebug("Файл {Path} ещё удерживается процессом передачи, повтор через 1 сек", item.FullPath);
                item.LastSeenUtc = DateTime.UtcNow;
                try { await Task.Delay(1000, ct); }
                catch (OperationCanceledException) { return; }
                continue;
            }

            // Файл полностью догружен, разблокирован и стабилен (> _quietPeriodSeconds)
            if (_pendingFiles.TryRemove(item.FullPath, out var removed))
            {
                var evt = new FileChangeEvent(removed.ChangeType, removed.FullPath, removed.OldFullPath, DateTimeOffset.UtcNow);
                _tracker.OnFileChanged(removed.ChangeType, removed.FullPath, removed.OldFullPath);
                FileDetected?.Invoke(evt);
                _logger.LogInformation("Файл полностью догружен и стабилизирован (тишина >{Seconds}с): {Path}",
                    _quietPeriodSeconds, removed.FullPath);
            }
            return;
        }
    }

    private static bool IsFileLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }

    private bool ShouldIgnore(string? fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return true;

        // 0. Игнорировать сам корневой каталог мониторинга (WatchPath) — он не является комплектом или версией
        if (HierarchyValidationHelper.ArePathsEqual(fullPath, _watchPath))
        {
            return true;
        }

        // 1. Игнорировать целевую папку выхода, если она расположена внутри WatchPath
        if (!string.IsNullOrWhiteSpace(_outputRoot) &&
            (HierarchyValidationHelper.ArePathsEqual(fullPath, _outputRoot) ||
             HierarchyValidationHelper.IsSubpathOf(fullPath, _outputRoot) ||
             fullPath.StartsWith(_outputRoot, PathComparison)))
        {
            return true;
        }

        // 2. Игнорировать локальные служебные подпапки _output внутри комплектов
        var segments = fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(s => s.Equals("_output", PathComparison)))
        {
            return true;
        }

        // 3. Игнорировать системные файлы и временные файлы
        string fileName = Path.GetFileName(fullPath);
        if (fileName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.StartsWith("~") ||
            fileName.StartsWith(".test_") ||
            fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        var ex = e.GetException();
        _logger.LogError(ex, "FileSystemWatcher error encountered. Initiating auto-recovery.");
        OnConnectionFailed(ex?.Message ?? "Сетевой сбой при отслеживании каталога.");
        StartRecovery();
    }

    private void OnConnectionFailed(string reason)
    {
        lock (_lock)
        {
            if (_watcher is not null)
            {
                try { _watcher.EnableRaisingEvents = false; } catch { /* ignore */ }
            }
            IsRunning = false;
            ConnectionStatus = StorageConnectionStatus.Disconnected;
            LastErrorMessage = reason;
        }

        NotifyStatusChanged(StorageConnectionStatus.Disconnected, reason);
    }

    private void StartRecovery()
    {
        lock (_lock)
        {
            if (_isRecovering || _isDisposed) return;
            _isRecovering = true;
            IsRunning = false;
            ConnectionStatus = StorageConnectionStatus.Disconnected;
        }

        // Fire-and-forget recovery loop on a background thread
        _ = Task.Run(async () =>
        {
            while (!_isDisposed)
            {
                await Task.Delay(5_000);

                if (_isDisposed) break;

                bool exists = false;
                try
                {
                    exists = Directory.Exists(_watchPath);
                }
                catch
                {
                    exists = false;
                }

                if (!exists) continue;

                try
                {
                    lock (_lock)
                    {
                        InitWatcher();
                        IsRunning = true;
                        ConnectionStatus = StorageConnectionStatus.Connected;
                        LastErrorMessage = null;
                        _isRecovering = false;
                    }

                    _logger.LogInformation("File monitor recovered successfully. WatchPath={WatchPath}", _watchPath);
                    NotifyStatusChanged(StorageConnectionStatus.Connected, null);
                    return;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("Recovery attempt failed, will retry in 5s. Path={WatchPath}. Reason: {Reason}", _watchPath, ex.Message);
                    _logger.LogDebug(ex, "Recovery attempt exception details for {WatchPath}", _watchPath);
                }
            }
        });
    }

    private void NotifyStatusChanged(StorageConnectionStatus status, string? errorMessage)
    {
        try
        {
            StatusChanged?.Invoke(this, new StorageStatusChangedEventArgs(status, _watchPath, errorMessage));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error executing StatusChanged handler.");
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        foreach (var kvp in _pendingFiles)
        {
            kvp.Value.Cancel();
        }
        _pendingFiles.Clear();

        Stop();
        _watcher?.Dispose();
    }
}
