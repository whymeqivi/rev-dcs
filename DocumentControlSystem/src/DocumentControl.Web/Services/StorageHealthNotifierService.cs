namespace DocumentControl.Web.Services;

using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Web.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Subscribes to storage health events from IFileSystemMonitorService and IOutputStorageService
/// and relays connection status changes to connected browsers in real time via SignalR.
/// </summary>
public sealed class StorageHealthNotifierService : IHostedService
{
    private readonly IFileSystemMonitorService _monitorService;
    private readonly IOutputStorageService _outputStorageService;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ILogger<StorageHealthNotifierService> _logger;
    private readonly IOptionsMonitor<TimeDisplayOptions>? _timeOptions;

    public StorageHealthNotifierService(
        IFileSystemMonitorService monitorService,
        IOutputStorageService outputStorageService,
        IHubContext<NotificationHub> hubContext,
        ILogger<StorageHealthNotifierService> logger,
        IOptionsMonitor<TimeDisplayOptions>? timeOptions = null)
    {
        _monitorService = monitorService;
        _outputStorageService = outputStorageService;
        _hubContext = hubContext;
        _logger = logger;
        _timeOptions = timeOptions;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _monitorService.StatusChanged += OnMonitorStorageStatusChanged;
        _monitorService.FileDetected += OnFileDetected;
        _outputStorageService.StatusChanged += OnOutputStorageStatusChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _monitorService.StatusChanged -= OnMonitorStorageStatusChanged;
        _monitorService.FileDetected -= OnFileDetected;
        _outputStorageService.StatusChanged -= OnOutputStorageStatusChanged;
        return Task.CompletedTask;
    }

    private void OnMonitorStorageStatusChanged(object? sender, StorageStatusChangedEventArgs e)
    {
        // Немедленно запускаем зондирование папки Выхода, так как она может находиться на том же сетевом сервере/шаре
        _outputStorageService.TriggerConnectivityProbe();

        _ = Task.Run(async () =>
        {
            try
            {
                // Real-time live status pill update (paths & errors strictly for Admins)
                await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(
                    NotificationHub.MonitorStatusChanged,
                    new
                    {
                        status = e.Status.ToString(),
                        isRunning = _monitorService.IsRunning,
                        watchPath = e.WatchPath,
                        errorMessage = e.ErrorMessage
                    });

                await _hubContext.Clients.Group(NotificationHub.NonAdminsGroup).SendAsync(
                    NotificationHub.MonitorStatusChanged,
                    new
                    {
                        status = e.Status.ToString(),
                        isRunning = _monitorService.IsRunning
                    });

                if (e.Status == StorageConnectionStatus.Disconnected)
                {
                    _logger.LogWarning("Monitor storage offline notification dispatched for {WatchPath}: {Error}",
                        e.WatchPath, e.ErrorMessage);

                    await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(
                        NotificationHub.SystemAlert,
                        new
                        {
                            source = "Storage",
                            severity = "Error",
                            title = "Сетевое хранилище недоступно",
                            message = $"Папка мониторинга недоступна: {e.WatchPath}. {(string.IsNullOrWhiteSpace(e.ErrorMessage) ? "Узел отключен или имя сети недоступно." : e.ErrorMessage)}",
                            timestamp = DateTime.UtcNow
                        });
                }
                else if (e.Status == StorageConnectionStatus.Connected)
                {
                    _logger.LogInformation("Monitor storage reconnected notification dispatched for {WatchPath}", e.WatchPath);

                    await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(
                        NotificationHub.SystemAlert,
                        new
                        {
                            source = "Storage",
                            severity = "Success",
                            title = "Связь с хранилищем восстановлена",
                            message = $"Связь с сетевой папкой {e.WatchPath} успешно восстановлена. Мониторинг активен.",
                            timestamp = DateTime.UtcNow
                        });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to broadcast storage health change to SignalR clients.");
            }
        });
    }

    private void OnOutputStorageStatusChanged(object? sender, StorageStatusChangedEventArgs e)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // Real-time live status pill update (paths & errors strictly for Admins)
                await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(
                    NotificationHub.OutputStorageStatusChanged,
                    new
                    {
                        isConfigured = _outputStorageService.IsConfigured,
                        status = e.Status.ToString(),
                        outputRoot = e.WatchPath,
                        sourceRoot = _outputStorageService.SourceRoot,
                        errorMessage = e.ErrorMessage
                    });

                await _hubContext.Clients.Group(NotificationHub.NonAdminsGroup).SendAsync(
                    NotificationHub.OutputStorageStatusChanged,
                    new
                    {
                        isConfigured = _outputStorageService.IsConfigured,
                        status = e.Status.ToString()
                    });

                if (e.Status == StorageConnectionStatus.Disconnected)
                {
                    _logger.LogWarning("Output storage offline notification dispatched for {WatchPath}: {Error}",
                        e.WatchPath, e.ErrorMessage);

                    await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(
                        NotificationHub.SystemAlert,
                        new
                        {
                            source = "OutputStorage",
                            severity = "Error",
                            title = "Папка выхода недоступна",
                            message = $"Папка выхода недоступна: {e.WatchPath}. {(string.IsNullOrWhiteSpace(e.ErrorMessage) ? "Узел отключен или сетевой ресурс недоступен." : e.ErrorMessage)}",
                            timestamp = DateTime.UtcNow
                        });
                }
                else if (e.Status == StorageConnectionStatus.Connected)
                {
                    _logger.LogInformation("Output storage reconnected notification dispatched for {WatchPath}", e.WatchPath);

                    await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(
                        NotificationHub.SystemAlert,
                        new
                        {
                            source = "OutputStorage",
                            severity = "Success",
                            title = "Связь с папкой выхода восстановлена",
                            message = $"Связь с целевой папкой выхода {e.WatchPath} успешно восстановлена.",
                            timestamp = DateTime.UtcNow
                        });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to broadcast output storage health change to SignalR clients.");
            }
        });
    }

    private void OnFileDetected(FileChangeEvent e)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await _hubContext.Clients.Group(NotificationHub.DocumentManagersGroup).SendAsync(
                    NotificationHub.FileDetected,
                    new
                    {
                        changeType = e.ChangeType,
                        fullPath = e.FullPath,
                        oldFullPath = e.OldFullPath,
                        detectedAt = e.DetectedAt.ToUnixTimeMilliseconds(),
                        timeFormatted = DisplayTimeHelper.Format(e.DetectedAt, _timeOptions?.CurrentValue, "HH:mm:ss")
                    });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to broadcast file detection to SignalR clients.");
            }
        });
    }
}
