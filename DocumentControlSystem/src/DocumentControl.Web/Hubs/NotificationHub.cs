namespace DocumentControl.Web.Hubs;

using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Security;
using DocumentControl.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

/// <summary>
/// SignalR hub for real-time notifications to connected client browsers.
/// [Authorize] secures the hub against unauthorized websocket connections.
/// </summary>
[Authorize]
public sealed class NotificationHub : Hub
{
    // Client-side event method names (aligned with app.js)
    public const string PackageStatusChanged = "packageStatusChanged";
    public const string VersionStatusChanged = "versionStatusChanged";
    public const string WorkerHeartbeat = "workerHeartbeat";
    public const string MonitorStatusChanged = "monitorStatusChanged";
    public const string OutputStorageStatusChanged = "outputStorageStatusChanged";
    public const string FileDetected = "fileDetected";
    public const string SystemAlert = "systemAlert";
    public const string NodeHealthChanged = "nodeHealthChanged";
    public const string ResyncProgress = "resyncProgress";

    public const string AdminsGroup = "Admins";
    public const string NonAdminsGroup = "NonAdmins";
    public const string DocumentManagersGroup = "DocumentManagers";

    public sealed record RedactedNodeHealthItem(string NodeName, bool IsOnline);

    public sealed class RedactedNodesHealthSummary
    {
        public int TotalConfigured { get; init; }
        public int ActiveCount { get; init; }
        public int OnlineCount { get; init; }
        public int OfflineCount { get; init; }
        public IReadOnlyList<RedactedNodeHealthItem> Nodes { get; init; } = Array.Empty<RedactedNodeHealthItem>();
    }

    public static RedactedNodesHealthSummary CreateRedactedNodeSummary(NodesHealthSummary full)
    {
        return new RedactedNodesHealthSummary
        {
            TotalConfigured = full.TotalConfigured,
            ActiveCount = full.ActiveCount,
            OnlineCount = full.OnlineCount,
            OfflineCount = full.OfflineCount,
            Nodes = full.Nodes
                .Select(n => new RedactedNodeHealthItem(
                    string.IsNullOrWhiteSpace(n.Name) ? "Узел" : n.Name,
                    n.IsOnline))
                .ToArray()
        };
    }

    private readonly IWorkerStatusService _workerStatus;
    private readonly IFileSystemMonitorService _fileMonitor;
    private readonly IOutputStorageService _outputStorage;
    private readonly INodeHealthMonitorService? _nodeHealthMonitor;
    private readonly IBackgroundResyncService? _backgroundResyncService;
    private readonly ILogger<NotificationHub> _logger;

    public NotificationHub(
        IWorkerStatusService workerStatus,
        IFileSystemMonitorService fileMonitor,
        IOutputStorageService outputStorage,
        ILogger<NotificationHub>? logger = null,
        INodeHealthMonitorService? nodeHealthMonitor = null,
        IBackgroundResyncService? backgroundResyncService = null)
    {
        _workerStatus = workerStatus;
        _fileMonitor = fileMonitor;
        _outputStorage = outputStorage;
        _logger = logger ?? NullLogger<NotificationHub>.Instance;
        _nodeHealthMonitor = nodeHealthMonitor;
        _backgroundResyncService = backgroundResyncService;
    }

    /// <summary>
    /// When a browser connects or reconnects, immediately dispatch real-time system status
    /// so the UI never displays outdated or falsely optimistic badges.
    /// </summary>
    public override async Task OnConnectedAsync()
    {
        var httpCtx = Context.GetHttpContext();
        string clientIp = httpCtx?.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
        var user = Context.User?.Identity?.Name ?? "авторизованный";
        bool isAdmin = Context.User?.IsInRole(RbacPolicies.RoleAdministrator) == true;
        bool isEditor = Context.User?.IsInRole(RbacPolicies.RoleEditor) == true;

        _logger.LogDebug("SignalR подключение к панели установлено: IP={ClientIp}, Пользователь={User}, IsAdmin={IsAdmin}, ConnectionId={ConnectionId}", clientIp, user, isAdmin, Context.ConnectionId);

        await Groups.AddToGroupAsync(Context.ConnectionId, isAdmin ? AdminsGroup : NonAdminsGroup);
        if (isAdmin || isEditor)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, DocumentManagersGroup);
        }

        // 1. Dispatch actual Worker process state
        await Clients.Caller.SendAsync(WorkerHeartbeat, new { isRunning = _workerStatus.IsWorkerAlive });

        // 2. Dispatch actual File System Monitor state (paths & errors strictly for Admins)
        if (isAdmin)
        {
            await Clients.Caller.SendAsync(MonitorStatusChanged, new
            {
                status = _fileMonitor.ConnectionStatus.ToString(),
                isRunning = _fileMonitor.IsRunning,
                watchPath = _fileMonitor.WatchPath,
                errorMessage = _fileMonitor.LastErrorMessage
            });
        }
        else
        {
            await Clients.Caller.SendAsync(MonitorStatusChanged, new
            {
                status = _fileMonitor.ConnectionStatus.ToString(),
                isRunning = _fileMonitor.IsRunning
            });
        }

        // 3. Dispatch Output storage state (paths & errors strictly for Admins)
        if (isAdmin)
        {
            await Clients.Caller.SendAsync(OutputStorageStatusChanged, new
            {
                isConfigured = _outputStorage.IsConfigured,
                status = _outputStorage.ConnectionStatus.ToString(),
                outputRoot = _outputStorage.OutputRoot,
                sourceRoot = _outputStorage.SourceRoot,
                errorMessage = _outputStorage.LastErrorMessage
            });
        }
        else
        {
            await Clients.Caller.SendAsync(OutputStorageStatusChanged, new
            {
                isConfigured = _outputStorage.IsConfigured,
                status = _outputStorage.ConnectionStatus.ToString()
            });
        }

        // 3.1 Dispatch Verifier Nodes live health state (redacted for NonAdmins)
        if (_nodeHealthMonitor != null)
        {
            var summary = _nodeHealthMonitor.GetCurrentSummary();
            object payload = isAdmin ? summary : CreateRedactedNodeSummary(summary);
            await Clients.Caller.SendAsync(NodeHealthChanged, payload);
        }

        // 3.2 Dispatch active/recent background resync states (Admins only)
        if (isAdmin && _backgroundResyncService != null)
        {
            foreach (var resyncStatus in _backgroundResyncService.GetAllStatuses())
            {
                await Clients.Caller.SendAsync(ResyncProgress, resyncStatus);
            }
        }

        // 4. Dispatch storage warning if remote UNC path is disconnected (Admins only — contains FS path)
        if (isAdmin && _fileMonitor.ConnectionStatus == StorageConnectionStatus.Disconnected)
        {
            await Clients.Caller.SendAsync(SystemAlert, new
            {
                source = "Storage",
                severity = "Error",
                title = "Сетевое хранилище недоступно",
                message = $"Папка мониторинга недоступна: {_fileMonitor.WatchPath}. {(string.IsNullOrWhiteSpace(_fileMonitor.LastErrorMessage) ? "Проверьте сетевое подключение к удаленному узлу." : _fileMonitor.LastErrorMessage)}",
                timestamp = DateTime.UtcNow
            });
        }

        // 5. Dispatch output storage warning if remote path is disconnected (Admins only — contains FS path)
        if (isAdmin && _outputStorage.IsConfigured && _outputStorage.ConnectionStatus == StorageConnectionStatus.Disconnected)
        {
            await Clients.Caller.SendAsync(SystemAlert, new
            {
                source = "OutputStorage",
                severity = "Error",
                title = "Папка выхода недоступна",
                message = $"Папка выхода недоступна: {_outputStorage.OutputRoot}. {(string.IsNullOrWhiteSpace(_outputStorage.LastErrorMessage) ? "Проверьте сетевое подключение к удаленному узлу." : _outputStorage.LastErrorMessage)}",
                timestamp = DateTime.UtcNow
            });
        }

        // 6. Dispatch worker stall warning if worker is offline while tasks await in queue
        if (!_workerStatus.IsWorkerAlive)
        {
            string msg = _workerStatus.StuckQueueCount > 0
                ? $"В очереди ожидает {_workerStatus.StuckQueueCount} комплект(ов). Запустите службу воркера для обработки."
                : "Фоновая служба воркера не активна.";

            await Clients.Caller.SendAsync(SystemAlert, new
            {
                source = "Worker",
                severity = "Error",
                title = "Фоновая служба воркера не запущена",
                message = msg,
                timestamp = DateTime.UtcNow
            });
        }

        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _logger.LogDebug(exception, "SignalR соединение с веб-панелью завершено: ConnectionId={ConnectionId}", Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }
}
