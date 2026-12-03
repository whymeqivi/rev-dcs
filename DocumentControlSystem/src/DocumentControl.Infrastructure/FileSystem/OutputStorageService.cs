namespace DocumentControl.Infrastructure.FileSystem;

using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Реализация сервиса управления папкой Выхода и фонового мониторинга её доступности.
/// </summary>
public sealed class OutputStorageService : IOutputStorageService
{
    private readonly string _outputRoot;
    private readonly string _sourceRoot;
    private readonly ILogger<OutputStorageService> _logger;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _probeSemaphore = new(1, 1);

    private bool _isDisposed;
    private StorageConnectionStatus _connectionStatus = StorageConnectionStatus.Stopped;
    private string? _lastErrorMessage;

    public OutputStorageService(
        IOptions<StorageOptions> storageOptions,
        IOptions<FileMonitorOptions> monitorOptions,
        ILogger<OutputStorageService> logger)
    {
        _logger = logger;
        _outputRoot = storageOptions.Value.OutputRoot?.Trim() ?? string.Empty;

        string src = storageOptions.Value.SourceRoot?.Trim() ?? string.Empty;
        _sourceRoot = !string.IsNullOrWhiteSpace(src) ? src : (monitorOptions.Value.WatchPath?.Trim() ?? string.Empty);

        if (IsConfigured)
        {
            _connectionStatus = StorageConnectionStatus.Connecting;
            _ = Task.Run(async () => await MonitorLoopAsync(_cts.Token));
        }
        else
        {
            _connectionStatus = StorageConnectionStatus.Stopped;
        }
    }

    public string OutputRoot => _outputRoot;
    public string SourceRoot => _sourceRoot;
    public bool IsConfigured => !string.IsNullOrWhiteSpace(_outputRoot);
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
        if (!IsConfigured)
        {
            // Fallback: локальная подпапка "_output" внутри комплекта в Источнике
            return Path.Combine(packageFolderPath, "_output", versionOutputFolderName);
        }

        string cleanPackagePath = packageFolderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string cleanOutputRoot = _outputRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // Защита от зацикливания: если комплект по ошибке зарегистрирован внутри папки Выхода
        if (!string.IsNullOrWhiteSpace(cleanOutputRoot) &&
            cleanPackagePath.StartsWith(cleanOutputRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Путь комплекта '{packageFolderPath}' находится внутри папки выхода '{_outputRoot}'. Рекурсивное зеркалирование запрещено.");
        }

        string cleanSourceRoot = _sourceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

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

        string targetPackageDir = Path.Combine(_outputRoot, relativeSubDir);
        return Path.Combine(targetPackageDir, versionOutputFolderName);
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        // Немедленная первая проверка при старте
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
        if (!IsConfigured || _isDisposed) return;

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
                var checkTask = Task.Run(() => Directory.Exists(_outputRoot));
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
                    _logger.LogInformation("Output storage connected: {Path}", _outputRoot);
                    NotifyStatusChanged(StorageConnectionStatus.Connected, null);
                }
                else
                {
                    _logger.LogWarning("Output storage unreachable: {Path}. Reason: {Reason}", _outputRoot, err);
                    NotifyStatusChanged(StorageConnectionStatus.Disconnected, err);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error probing output storage: {Path}", _outputRoot);
        }
        finally
        {
            _probeSemaphore.Release();
        }
    }

    private void NotifyStatusChanged(StorageConnectionStatus status, string? errorMessage)
    {
        try
        {
            StatusChanged?.Invoke(this, new StorageStatusChangedEventArgs(status, _outputRoot, errorMessage));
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
