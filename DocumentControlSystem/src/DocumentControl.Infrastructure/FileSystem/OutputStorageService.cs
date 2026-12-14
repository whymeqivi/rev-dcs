namespace DocumentControl.Infrastructure.FileSystem;

using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Реализация сервиса управления папкой Выхода и фонового мониторинга её доступности.
/// </summary>
public sealed class OutputStorageService : IOutputStorageService, IDisposable
{
    private readonly IOptionsMonitor<StorageOptions> _storageOptions;
    private readonly IOptionsMonitor<FileMonitorOptions> _monitorOptions;
    private readonly ILogger<OutputStorageService> _logger;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _probeSemaphore = new(1, 1);

    private bool _isDisposed;
    private StorageConnectionStatus _connectionStatus = StorageConnectionStatus.Stopped;
    private string? _lastErrorMessage;

    public OutputStorageService(
        IOptionsMonitor<StorageOptions> storageOptions,
        IOptionsMonitor<FileMonitorOptions> monitorOptions,
        ILogger<OutputStorageService> logger)
    {
        _storageOptions = storageOptions ?? throw new ArgumentNullException(nameof(storageOptions));
        _monitorOptions = monitorOptions ?? throw new ArgumentNullException(nameof(monitorOptions));
        _logger = logger;

        if (IsConfigured)
        {
            _connectionStatus = StorageConnectionStatus.Connecting;
        }
        else
        {
            _connectionStatus = StorageConnectionStatus.Stopped;
        }

        _ = Task.Run(async () => await MonitorLoopAsync(_cts.Token));
    }

    public string OutputRoot => (_storageOptions.CurrentValue.OutputRoot ?? string.Empty).Trim();

    public string SourceRoot
    {
        get
        {
            string src = (_storageOptions.CurrentValue.SourceRoot ?? string.Empty).Trim();
            return !string.IsNullOrWhiteSpace(src) ? src : (_monitorOptions.CurrentValue.WatchPath ?? string.Empty).Trim();
        }
    }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(OutputRoot);
    public StorageConnectionStatus ConnectionStatus => _connectionStatus;
    public string? LastErrorMessage => _lastErrorMessage;

    public event EventHandler<StorageStatusChangedEventArgs>? StatusChanged;

    /// <inheritdoc />
    public void TriggerConnectivityProbe()
    {
        if (!IsConfigured || _isDisposed) return;
        _ = Task.Run(async () => await ProbeConnectivityAsync());
    }

    /// <inheritdoc />
    public string ResolveOutputVersionFolder(string packageFolderPath, string packageName, string versionOutputFolderName)
    {
        string outputRoot = OutputRoot;
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            // Fallback: локальная подпапка "_output" внутри комплекта в Источнике
            return Path.Combine(packageFolderPath, "_output", versionOutputFolderName);
        }

        string cleanPackagePath = packageFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string cleanOutputRoot = outputRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Защита от зацикливания: если комплект по ошибке зарегистрирован внутри папки Выхода
        if (!string.IsNullOrWhiteSpace(cleanOutputRoot) &&
            cleanPackagePath.StartsWith(cleanOutputRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Путь комплекта '{packageFolderPath}' находится внутри папки выхода '{outputRoot}'. Рекурсивное зеркалирование запрещено.");
        }

        string cleanSourceRoot = SourceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        string relativeSubDir;
        if (!string.IsNullOrWhiteSpace(cleanSourceRoot) &&
            cleanPackagePath.StartsWith(cleanSourceRoot, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                relativeSubDir = Path.GetRelativePath(cleanSourceRoot, cleanPackagePath);
            }
            catch
            {
                relativeSubDir = packageName;
            }
        }
        else
        {
            // Если комплект зарегистрирован вне SourceRoot — проецируем по имени комплекта
            relativeSubDir = packageName;
        }

        if (relativeSubDir.StartsWith("..") || Path.IsPathRooted(relativeSubDir))
        {
            relativeSubDir = packageName;
        }

        string targetPackageDir = Path.Combine(outputRoot, relativeSubDir);
        return Path.Combine(targetPackageDir, versionOutputFolderName);
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        // Немедленная первая проверка при старте, если настроено
        await ProbeConnectivityAsync();

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(5000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_isDisposed) break;
            await ProbeConnectivityAsync();
        }
    }

    private async Task ProbeConnectivityAsync()
    {
        if (_isDisposed) return;

        string outputRoot = OutputRoot;
        if (string.IsNullOrWhiteSpace(outputRoot))
        {
            bool changedToStopped = false;
            lock (_lock)
            {
                if (_connectionStatus != StorageConnectionStatus.Stopped)
                {
                    _connectionStatus = StorageConnectionStatus.Stopped;
                    _lastErrorMessage = null;
                    changedToStopped = true;
                }
            }
            if (changedToStopped)
            {
                NotifyStatusChanged(StorageConnectionStatus.Stopped, string.Empty, null);
            }
            return;
        }

        // Предотвращаем наложение нескольких параллельных проверок
        if (!await _probeSemaphore.WaitAsync(0))
        {
            return;
        }

        try
        {
            bool exists = false;
            string? err = null;

            try
            {
                // Таймаут 3 секунды, чтобы предотвратить зависание потока при сетевом сбое SMB
                var checkTask = Task.Run(() => Directory.Exists(outputRoot));
                var delayTask = Task.Delay(TimeSpan.FromSeconds(3));
                var completed = await Task.WhenAny(checkTask, delayTask);

                if (completed == checkTask)
                {
                    exists = await checkTask;
                    if (!exists)
                    {
                        err = "Сетевой путь выхода недоступен или сервер выключен.";
                    }
                }
                else
                {
                    exists = false;
                    err = "Таймаут подключения к папке выхода (сеть недоступна).";
                }
            }
            catch (Exception ex)
            {
                exists = false;
                err = ex.Message;
            }

            StorageConnectionStatus newStatus = exists
                ? StorageConnectionStatus.Connected
                : StorageConnectionStatus.Disconnected;

            bool statusChanged = false;
            lock (_lock)
            {
                if (_connectionStatus != newStatus || (!exists && _lastErrorMessage != err))
                {
                    _connectionStatus = newStatus;
                    _lastErrorMessage = exists ? null : err;
                    statusChanged = true;
                }
            }

            if (statusChanged)
            {
                if (newStatus == StorageConnectionStatus.Connected)
                {
                    _logger.LogInformation("Output storage connected: {Path}", outputRoot);
                    NotifyStatusChanged(StorageConnectionStatus.Connected, outputRoot, null);
                }
                else
                {
                    _logger.LogWarning("Output storage unreachable: {Path}. Reason: {Reason}", outputRoot, err);
                    NotifyStatusChanged(StorageConnectionStatus.Disconnected, outputRoot, err);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error probing output storage: {Path}", outputRoot);
        }
        finally
        {
            _probeSemaphore.Release();
        }
    }

    private void NotifyStatusChanged(StorageConnectionStatus status, string outputRoot, string? errorMessage)
    {
        try
        {
            StatusChanged?.Invoke(this, new StorageStatusChangedEventArgs(status, outputRoot, errorMessage));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error firing OutputStorage StatusChanged event");
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _cts.Cancel();
        _cts.Dispose();
        _probeSemaphore.Dispose();
    }
}
