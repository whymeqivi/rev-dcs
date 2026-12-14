using System.Collections.Concurrent;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Sync;
using DocumentControl.Web.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocumentControl.Web.Services;

/// <summary>
/// Snapshot of a node's background full resync progress.
/// </summary>
public sealed record ResyncNodeStatus
{
    public string NodeId { get; init; } = string.Empty;
    public bool IsRunning { get; init; }
    public int TotalCount { get; init; }
    public int ProcessedCount { get; init; }
    public double Percent { get; init; }
    public DateTime? StartedAtUtc { get; init; }
    public DateTime? CompletedAtUtc { get; init; }
    public DateTime? LastProgressLogUtc { get; init; }
    public string? LastError { get; init; }
    public bool IsCompleted { get; init; }
}

/// <summary>
/// Result of attempting to start a background full resync for a node.
/// </summary>
public sealed record StartResyncResult(bool Started, string Message, ResyncNodeStatus Status);

/// <summary>
/// Manages background full resync operations for Verifier edge nodes outside HTTP request lifetimes.
/// </summary>
public interface IBackgroundResyncService
{
    /// <summary>
    /// Starts a background full resync for <paramref name="nodeId"/> if one is not already running.
    /// </summary>
    StartResyncResult StartResync(string nodeId, string initiatedBy, string initiatedRole, string? clientIp);

    /// <summary>
    /// Returns the current or most recent resync status for all nodes.
    /// </summary>
    IReadOnlyList<ResyncNodeStatus> GetAllStatuses();

    /// <summary>
    /// Returns the current or most recent resync status for a specific node, if any.
    /// </summary>
    ResyncNodeStatus? GetStatus(string nodeId);
}

/// <summary>
/// Singleton hosted service that executes <see cref="INodeSyncService.FullResyncAsync"/> in the background
/// using the host stopping token, logs progress every 10 seconds, broadcasts SignalR "resyncProgress" events,
/// and records an audit entry upon completion or failure.
/// </summary>
public sealed class BackgroundResyncService : IBackgroundResyncService, IHostedService, IDisposable
{
    public const string ResyncProgressEvent = "resyncProgress";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ILogger<BackgroundResyncService> _logger;
    private readonly IUserActionAuditService? _auditService;

    private readonly ConcurrentDictionary<string, MutableResyncState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _runningTasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _shutdownCts = new();

    internal TimeSpan ProgressInterval { get; set; } = TimeSpan.FromSeconds(10);

    public BackgroundResyncService(
        IServiceScopeFactory scopeFactory,
        IHubContext<NotificationHub> hubContext,
        ILogger<BackgroundResyncService> logger,
        IUserActionAuditService? auditService = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _hubContext = hubContext ?? throw new ArgumentNullException(nameof(hubContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _auditService = auditService;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _shutdownCts.Cancel();
        var tasks = _runningTasks.Values.ToArray();
        if (tasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch
            {
                // Best-effort wait on shutdown
            }
        }
    }

    public StartResyncResult StartResync(string nodeId, string initiatedBy, string initiatedRole, string? clientIp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        var state = _states.GetOrAdd(nodeId, id => new MutableResyncState(id));
        ResyncNodeStatus snapshot;

        lock (state.SyncRoot)
        {
            if (state.IsRunning)
            {
                snapshot = state.ToSnapshot();
                return new StartResyncResult(
                    Started: false,
                    Message: $"Синхронизация ноды «{nodeId}» уже выполняется ({snapshot.Percent:F1}% — {snapshot.ProcessedCount}/{snapshot.TotalCount}).",
                    Status: snapshot);
            }

            state.IsRunning = true;
            state.TotalCount = 0;
            state.ProcessedCount = 0;
            state.StartedAtUtc = DateTime.UtcNow;
            state.CompletedAtUtc = null;
            state.LastProgressLogUtc = state.StartedAtUtc;
            state.LastError = null;
            state.IsCompleted = false;
            snapshot = state.ToSnapshot();
        }

        var task = Task.Run(() => RunResyncAsync(nodeId, state, initiatedBy, initiatedRole, clientIp, _shutdownCts.Token), CancellationToken.None);
        _runningTasks[nodeId] = task;

        return new StartResyncResult(
            Started: true,
            Message: $"Фоновая синхронизация ноды «{nodeId}» запущена. Прогресс обновляется каждые 10 секунд.",
            Status: snapshot);
    }

    public IReadOnlyList<ResyncNodeStatus> GetAllStatuses()
    {
        return _states.Values
            .Select(s =>
            {
                lock (s.SyncRoot)
                {
                    return s.ToSnapshot();
                }
            })
            .OrderBy(s => s.NodeId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public ResyncNodeStatus? GetStatus(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
            return null;

        if (!_states.TryGetValue(nodeId, out var state))
            return null;

        lock (state.SyncRoot)
        {
            return state.ToSnapshot();
        }
    }

    private async Task RunResyncAsync(
        string nodeId,
        MutableResyncState state,
        string initiatedBy,
        string initiatedRole,
        string? clientIp,
        CancellationToken stoppingToken)
    {
        using var progressLoopCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task? progressLoopTask = null;

        try
        {
            // Initial log and SignalR broadcast on start
            var initialSnapshot = SnapshotWithLogTimestamp(state);
            _logger.LogInformation(
                "Полная синхронизация ноды '{NodeId}': {Percent:F1}% ({Processed}/{Total})",
                nodeId, initialSnapshot.Percent, initialSnapshot.ProcessedCount, initialSnapshot.TotalCount);
            await BroadcastProgressAsync(initialSnapshot);

            progressLoopTask = RunPeriodicProgressLoopAsync(nodeId, state, progressLoopCts.Token);

            var progress = new Progress<ResyncProgressInfo>(info =>
            {
                lock (state.SyncRoot)
                {
                    state.TotalCount = info.TotalCount;
                    state.ProcessedCount = info.ProcessedCount;
                }
            });

            using var scope = _scopeFactory.CreateScope();
            var nodeSyncService = scope.ServiceProvider.GetRequiredService<INodeSyncService>();

            int pushedCount = await nodeSyncService.FullResyncAsync(nodeId, progress, forceOverwrite: true, stoppingToken);

            ResyncNodeStatus completedSnapshot;
            lock (state.SyncRoot)
            {
                if (state.TotalCount < pushedCount)
                    state.TotalCount = pushedCount;
                state.ProcessedCount = pushedCount;
                state.IsRunning = false;
                state.IsCompleted = true;
                state.CompletedAtUtc = DateTime.UtcNow;
                state.LastProgressLogUtc = state.CompletedAtUtc;
                state.LastError = null;
                completedSnapshot = state.ToSnapshot();
            }

            _logger.LogInformation(
                "Полная синхронизация ноды '{NodeId}': {Percent:F1}% ({Processed}/{Total})",
                nodeId, completedSnapshot.Percent, completedSnapshot.ProcessedCount, completedSnapshot.TotalCount);
            await BroadcastProgressAsync(completedSnapshot);

            await WriteAuditAsync(
                initiatedBy,
                initiatedRole,
                nodeId,
                $"Фоновая пересинхронизация БД завершена. Отправлено записей: {pushedCount}",
                clientIp,
                success: true);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            ResyncNodeStatus canceledSnapshot;
            lock (state.SyncRoot)
            {
                state.IsRunning = false;
                state.IsCompleted = false;
                state.CompletedAtUtc = DateTime.UtcNow;
                state.LastProgressLogUtc = state.CompletedAtUtc;
                state.LastError = "Операция прервана остановкой службы.";
                canceledSnapshot = state.ToSnapshot();
            }

            _logger.LogWarning("Фоновая синхронизация ноды '{NodeId}' прервана остановкой службы.", nodeId);
            await BroadcastProgressAsync(canceledSnapshot);
        }
        catch (Exception ex)
        {
            ResyncNodeStatus errorSnapshot;
            lock (state.SyncRoot)
            {
                state.IsRunning = false;
                state.IsCompleted = false;
                state.CompletedAtUtc = DateTime.UtcNow;
                state.LastProgressLogUtc = state.CompletedAtUtc;
                state.LastError = ex.Message;
                errorSnapshot = state.ToSnapshot();
            }

            _logger.LogError(ex, "Ошибка фоновой синхронизации ноды '{NodeId}': {Error}", nodeId, ex.Message);
            await BroadcastProgressAsync(errorSnapshot);

            await WriteAuditAsync(
                initiatedBy,
                initiatedRole,
                nodeId,
                $"Ошибка фоновой пересинхронизации БД: {ex.Message}",
                clientIp,
                success: false);
        }
        finally
        {
            progressLoopCts.Cancel();
            if (progressLoopTask != null)
            {
                try
                {
                    await progressLoopTask;
                }
                catch
                {
                    // Ignore cancellation
                }
            }

            _runningTasks.TryRemove(nodeId, out _);
        }
    }

    private async Task RunPeriodicProgressLoopAsync(
        string nodeId,
        MutableResyncState state,
        CancellationToken ct)
    {
        var interval = ProgressInterval > TimeSpan.Zero ? ProgressInterval : TimeSpan.FromSeconds(10);
        using var timer = new PeriodicTimer(interval);

        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                ResyncNodeStatus snapshot;
                lock (state.SyncRoot)
                {
                    if (!state.IsRunning)
                        break;

                    state.LastProgressLogUtc = DateTime.UtcNow;
                    snapshot = state.ToSnapshot();
                }

                _logger.LogInformation(
                    "Полная синхронизация ноды '{NodeId}': {Percent:F1}% ({Processed}/{Total})",
                    nodeId, snapshot.Percent, snapshot.ProcessedCount, snapshot.TotalCount);
                await BroadcastProgressAsync(snapshot);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal completion
        }
    }

    private static ResyncNodeStatus SnapshotWithLogTimestamp(MutableResyncState state)
    {
        lock (state.SyncRoot)
        {
            state.LastProgressLogUtc = DateTime.UtcNow;
            return state.ToSnapshot();
        }
    }

    private async Task BroadcastProgressAsync(ResyncNodeStatus status)
    {
        try
        {
            await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(ResyncProgressEvent, status);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Не удалось отправить SignalR событие resyncProgress для ноды '{NodeId}'.", status.NodeId);
        }
    }

    private async Task WriteAuditAsync(
        string user,
        string role,
        string nodeId,
        string details,
        string? clientIp,
        bool success)
    {
        if (_auditService is null)
            return;

        try
        {
            await _auditService.LogAsync(
                user,
                role,
                "FullResyncNode",
                target: nodeId,
                details: details,
                ipAddress: clientIp,
                success: success,
                ct: CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось записать аудит FullResyncNode для ноды '{NodeId}'.", nodeId);
        }
    }

    private int _disposed;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try { _shutdownCts.Cancel(); } catch (ObjectDisposedException) { }
        _shutdownCts.Dispose();
    }

    private sealed class MutableResyncState
    {
        public object SyncRoot { get; } = new();
        public string NodeId { get; }
        public bool IsRunning { get; set; }
        public int TotalCount { get; set; }
        public int ProcessedCount { get; set; }
        public DateTime? StartedAtUtc { get; set; }
        public DateTime? CompletedAtUtc { get; set; }
        public DateTime? LastProgressLogUtc { get; set; }
        public string? LastError { get; set; }
        public bool IsCompleted { get; set; }

        public MutableResyncState(string nodeId)
        {
            NodeId = nodeId;
        }

        public ResyncNodeStatus ToSnapshot()
        {
            double percent = TotalCount > 0
                ? Math.Round(Math.Clamp(ProcessedCount * 100.0 / TotalCount, 0.0, 100.0), 1)
                : (IsCompleted ? 100.0 : 0.0);

            return new ResyncNodeStatus
            {
                NodeId = NodeId,
                IsRunning = IsRunning,
                TotalCount = TotalCount,
                ProcessedCount = ProcessedCount,
                Percent = percent,
                StartedAtUtc = StartedAtUtc,
                CompletedAtUtc = CompletedAtUtc,
                LastProgressLogUtc = LastProgressLogUtc,
                LastError = LastError,
                IsCompleted = IsCompleted
            };
        }
    }
}
