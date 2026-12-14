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
/// Linux SMB/CIFS/NFS snapshot polling fallback (since Linux inotify does not receive remote CIFS/NFS events),
/// live IOptionsMonitor reload, and a sliding quiet-window (debounce) ensuring files are completely transferred before surfacing.
/// </summary>
public sealed class FileSystemMonitorService : IFileSystemMonitorService
{
    private string _watchPath;
    private string _outputRoot;
    private int _quietPeriodSeconds;
    private readonly ChangeTrackingService _tracker;
    private readonly ILogger<FileSystemMonitorService> _logger;
    private readonly IDisposable? _monitorOptionsSub;
    private readonly IDisposable? _storageOptionsSub;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly ConcurrentDictionary<string, PendingFileSettling> _pendingFiles = new(PathComparer);
    private readonly ConcurrentDictionary<string, DateTime> _recentEvents = new(PathComparer);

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
    private CancellationTokenSource? _pollCts;
    private HashSet<string> _knownDirs = new(PathComparer);
    private Dictionary<string, (long Length, DateTime LastWriteUtc)> _knownFiles = new(PathComparer);
    private bool _snapshotInitialized;
    private bool _isDisposed;
    private bool _isRecovering;
    private readonly object _lock = new();

    public FileSystemMonitorService(
        IOptionsMonitor<FileMonitorOptions> options,
        IOptionsMonitor<StorageOptions> storageOptions,
        ChangeTrackingService tracker,
        ILogger<FileSystemMonitorService> logger)
    {
        var mon = options.CurrentValue;
        _watchPath = mon.WatchPath?.Trim() ?? string.Empty;
        _outputRoot = storageOptions.CurrentValue.OutputRoot?.Trim() ?? string.Empty;
        _quietPeriodSeconds = mon.QuietPeriodSeconds > 0 ? mon.QuietPeriodSeconds : 3;
        _tracker = tracker;
        _logger = logger;

        _monitorOptionsSub = options.OnChange(OnMonitorOptionsChanged);
        _storageOptionsSub = storageOptions.OnChange(s =>
        {
            lock (_lock)
            {
                _outputRoot = s.OutputRoot?.Trim() ?? string.Empty;
            }
        });
    }

    private void OnMonitorOptionsChanged(FileMonitorOptions updated)
    {
        if (_isDisposed) return;

        string newWatch = updated.WatchPath?.Trim() ?? string.Empty;
        int newQuiet = updated.QuietPeriodSeconds > 0 ? updated.QuietPeriodSeconds : 3;
        bool watchChanged;

        lock (_lock)
        {
            _quietPeriodSeconds = newQuiet;
            watchChanged = !string.Equals(_watchPath, newWatch, PathComparison);
            if (!watchChanged) return;
            _watchPath = newWatch;
        }

        _logger.LogInformation("WatchPath изменён в конфигурации на '{WatchPath}'. Перезапуск файлового мониторинга на лету...", newWatch);
        Stop();
        if (!string.IsNullOrWhiteSpace(newWatch))
        {
            Start();
        }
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
        _ = Task.Run(TryConnectOrRecover);
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopLinuxPollerLocked();
            if (_watcher is not null)
            {
                try { _watcher.EnableRaisingEvents = false; } catch { }
            }
            IsRunning = false;
            _isRecovering = false;
            ConnectionStatus = StorageConnectionStatus.Stopped;
        }

        NotifyStatusChanged(StorageConnectionStatus.Stopped, null);
    }

    private void TryConnectOrRecover()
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

        _watcher.Created += (_, e) => OnWatcherFsEvent("Created", e.FullPath, null);
        _watcher.Changed += (_, e) => OnWatcherFsEvent("Changed", e.FullPath, null);
        _watcher.Deleted += (_, e) => OnWatcherFsEvent("Deleted", e.FullPath, null);
        _watcher.Renamed += (_, e) => OnWatcherFsEvent("Renamed", e.FullPath, e.OldFullPath);
        _watcher.Error += OnWatcherError;

        // На Linux inotify не получает удалённые события от сетевых SMB/CIFS/NFS-шар —
        // запускаем лёгкий фоновый поллинг снимка каталога (каждые 3 сек) в дополнение к inotify.
        if (OperatingSystem.IsLinux())
        {
            StartLinuxPollerLocked();
        }
    }

    private void OnWatcherFsEvent(string type, string path, string? oldPath)
    {
        MarkRecentEvent(type, path);
        Raise(type, path, oldPath);
    }

    private void MarkRecentEvent(string type, string path)
    {
        var now = DateTime.UtcNow;
        _recentEvents[$"{type}|{path}"] = now;
        if (_recentEvents.Count > 2048)
        {
            var cutoff = now.AddSeconds(-30);
            foreach (var kv in _recentEvents)
            {
                if (kv.Value < cutoff)
                    _recentEvents.TryRemove(kv.Key, out _);
            }
        }
    }

    private bool WasRecentlyReported(string type, string path)
    {
        if (_recentEvents.TryGetValue($"{type}|{path}", out var seenUtc))
        {
            return (DateTime.UtcNow - seenUtc) < TimeSpan.FromSeconds(10);
        }
        return false;
    }

    private void StopLinuxPollerLocked()
    {
        if (_pollCts is not null)
        {
            try { _pollCts.Cancel(); _pollCts.Dispose(); } catch { }
            _pollCts = null;
        }
        _snapshotInitialized = false;
        _knownDirs.Clear();
        _knownFiles.Clear();
    }

    private void StartLinuxPollerLocked()
    {
        StopLinuxPollerLocked();
        var cts = new CancellationTokenSource();
        _pollCts = cts;
        string watchSnapshotPath = _watchPath;

        _ = Task.Run(() => RunLinuxPollingLoopAsync(watchSnapshotPath, cts.Token));
    }

    private async Task RunLinuxPollingLoopAsync(string watchPath, CancellationToken ct)
    {
        try
        {
            // Первичный снимок существующих файлов и папок (не генерирует ложных событий при старте)
            var (initDirs, initFiles) = ScanDirectorySnapshot(watchPath);
            lock (_lock)
            {
                _knownDirs = initDirs;
                _knownFiles = initFiles;
                _snapshotInitialized = true;
            }
            _logger.LogInformation("Linux SMB/CIFS поллинг мониторинга активен ({Dirs} папок, {Files} файлов в снимке): {WatchPath}",
                initDirs.Count, initFiles.Count, watchPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось снять первичный снимок каталога мониторинга: {WatchPath}", watchPath);
        }

        while (!ct.IsCancellationRequested && !_isDisposed)
        {
            try { await Task.Delay(3_000, ct); }
            catch (OperationCanceledException) { return; }

            if (ct.IsCancellationRequested || _isDisposed) return;

            try
            {
                if (!Directory.Exists(watchPath))
                {
                    _logger.LogWarning("Каталог мониторинга стал недоступен при проверке поллингом: {WatchPath}", watchPath);
                    OnConnectionFailed("Сетевой путь недоступен или шара отмонтирована.");
                    StartRecovery();
                    return;
                }

                var (currDirs, currFiles) = ScanDirectorySnapshot(watchPath);

                // Защита от ложного массового удаления при кратковременном отвале SMB/CIFS-шары:
                // если на диске внезапно стало 0 папок и 0 файлов, хотя раньше были объекты —
                // перепроверяем через 1.5 сек и не генерируем фальшивые Deleted-события при сбое монтирования.
                bool hadEntries;
                lock (_lock)
                {
                    hadEntries = _snapshotInitialized && (_knownDirs.Count > 0 || _knownFiles.Count > 0);
                }
                if (hadEntries && currDirs.Count == 0 && currFiles.Count == 0)
                {
                    try { await Task.Delay(1_500, ct); }
                    catch (OperationCanceledException) { return; }

                    if (!Directory.Exists(watchPath))
                    {
                        OnConnectionFailed("Сетевой путь недоступен или шара отмонтирована.");
                        StartRecovery();
                        return;
                    }

                    (currDirs, currFiles) = ScanDirectorySnapshot(watchPath);
                    if (currDirs.Count == 0 && currFiles.Count == 0 && IsLinuxMountPointUnmounted(watchPath))
                    {
                        _logger.LogWarning("Точка монтирования {WatchPath} отмонтирована — пропускаем diff и запускаем восстановление.", watchPath);
                        OnConnectionFailed("Сетевая шара временно отмонтирована.");
                        StartRecovery();
                        return;
                    }
                }

                List<string> createdDirs = [];
                List<string> deletedDirs = [];
                List<(string Type, string Path)> fileEvents = [];

                lock (_lock)
                {
                    if (!_snapshotInitialized)
                    {
                        _knownDirs = currDirs;
                        _knownFiles = currFiles;
                        _snapshotInitialized = true;
                        continue;
                    }

                    foreach (var d in currDirs)
                    {
                        if (!_knownDirs.Contains(d))
                            createdDirs.Add(d);
                    }
                    foreach (var d in _knownDirs)
                    {
                        if (!currDirs.Contains(d))
                            deletedDirs.Add(d);
                    }

                    foreach (var (fPath, meta) in currFiles)
                    {
                        if (!_knownFiles.TryGetValue(fPath, out var prev))
                        {
                            fileEvents.Add(("Created", fPath));
                        }
                        else if (prev.Length != meta.Length || prev.LastWriteUtc != meta.LastWriteUtc)
                        {
                            fileEvents.Add(("Changed", fPath));
                        }
                    }
                    foreach (var fPath in _knownFiles.Keys)
                    {
                        if (!currFiles.ContainsKey(fPath))
                            fileEvents.Add(("Deleted", fPath));
                    }

                    _knownDirs = currDirs;
                    _knownFiles = currFiles;
                }

                foreach (var d in createdDirs)
                {
                    if (!WasRecentlyReported("Created", d))
                    {
                        MarkRecentEvent("Created", d);
                        Raise("Created", d, null);
                    }
                }
                foreach (var d in deletedDirs)
                {
                    if (!WasRecentlyReported("Deleted", d))
                    {
                        MarkRecentEvent("Deleted", d);
                        Raise("Deleted", d, null);
                    }
                }
                foreach (var (type, fPath) in fileEvents)
                {
                    if (!WasRecentlyReported(type, fPath))
                    {
                        MarkRecentEvent(type, fPath);
                        Raise(type, fPath, null);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                _logger.LogWarning(ex, "Сбой чтения каталога мониторинга (сеть/SMB): {WatchPath}. Переход в режим восстановления.", watchPath);
                OnConnectionFailed($"Сбой доступа к сетевой папке: {ex.Message}");
                StartRecovery();
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Ошибка итерации Linux-поллинга для {WatchPath}", watchPath);
            }
        }
    }

    private static bool IsLinuxMountPointUnmounted(string path)
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            if (!File.Exists("/etc/fstab") || !File.Exists("/proc/mounts")) return false;
            string norm = path.TrimEnd('/');
            bool configuredInFstab = File.ReadLines("/etc/fstab")
                .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'))
                .Select(l => l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Any(cols => cols.Length >= 2 && string.Equals(cols[1].Replace("\\040", " ").TrimEnd('/'), norm, StringComparison.Ordinal));

            if (!configuredInFstab) return false;

            bool currentlyMounted = File.ReadLines("/proc/mounts")
                .Select(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                .Any(cols => cols.Length >= 3 &&
                             !string.Equals(cols[2], "autofs", StringComparison.Ordinal) &&
                             string.Equals(cols[1].Replace("\\040", " ").TrimEnd('/'), norm, StringComparison.Ordinal));

            return !currentlyMounted;
        }
        catch
        {
            return false;
        }
    }

    private (HashSet<string> Dirs, Dictionary<string, (long Length, DateTime LastWriteUtc)> Files) ScanDirectorySnapshot(string rootPath)
    {
        var dirs = new HashSet<string>(PathComparer);
        var files = new Dictionary<string, (long Length, DateTime LastWriteUtc)>(PathComparer);

        var enumOpts = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0)
        {
            string current = stack.Pop();
            bool isRoot = string.Equals(current, rootPath, PathComparison);

            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(current, "*", enumOpts).ToList(); }
            catch when (!isRoot) { continue; }

            foreach (var sub in subDirs)
            {
                if (ShouldIgnore(sub)) continue;
                dirs.Add(sub);
                stack.Push(sub);
            }

            IEnumerable<string> subFiles;
            try { subFiles = Directory.EnumerateFiles(current, "*", enumOpts).ToList(); }
            catch when (!isRoot) { continue; }

            foreach (var f in subFiles)
            {
                if (ShouldIgnore(f)) continue;
                try
                {
                    var fi = new FileInfo(f);
                    files[f] = (fi.Length, fi.LastWriteTimeUtc);
                }
                catch { }
            }
        }

        return (dirs, files);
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
            FileDetected?.Invoke(new FileChangeEvent("Deleted", path, oldPath, DateTimeOffset.UtcNow));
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
                FileDetected?.Invoke(new FileChangeEvent("Renamed", path, oldPath, DateTimeOffset.UtcNow));
                return;
            }

            EnqueueOrUpdateSettling("Renamed", path, oldPath);
            return;
        }

        // type == "Created" или "Changed"
        if (Directory.Exists(path))
        {
            _tracker.OnFileChanged(type, path, oldPath);
            FileDetected?.Invoke(new FileChangeEvent(type, path, oldPath, DateTimeOffset.UtcNow));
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
            fileName.StartsWith(".dcs_probe_") ||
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
            StopLinuxPollerLocked();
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

        _monitorOptionsSub?.Dispose();
        _storageOptionsSub?.Dispose();

        foreach (var kvp in _pendingFiles)
        {
            kvp.Value.Cancel();
        }
        _pendingFiles.Clear();

        Stop();
        _watcher?.Dispose();
    }
}
