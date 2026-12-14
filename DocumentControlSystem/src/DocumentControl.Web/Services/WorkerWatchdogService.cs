namespace DocumentControl.Web.Services;

using System.Text.Json;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Domain.Enums;
using DocumentControl.Web.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Monitors cross-process Worker engine heartbeat and queues.
/// Broadcasts live SignalR notifications to all connected clients on worker status transitions or queue stalls.
/// </summary>
public sealed class WorkerWatchdogService : BackgroundService, IWorkerStatusService
{
    private readonly IConfiguration _configuration;
    private readonly IOptionsMonitor<WorkerOptions> _workerOptions;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<WorkerWatchdogService> _logger;

    private bool _isWorkerAlive;
    private DateTime? _lastHeartbeatUtc;
    private int _stuckQueueCount;
    private bool? _lastBroadcastedState;
    private DateTime _lastQueueAlertTime = DateTime.MinValue;

    private readonly Dictionary<Guid, (PackageStatus Status, string? ErrorMessage)> _trackedPackages = new();
    private readonly Dictionary<int, (VersionStatus Status, string? ErrorMessage)> _trackedVersions = new();
    private DateTimeOffset _lastPackageCheckTime = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastVersionCheckTime = DateTimeOffset.UtcNow;

    public WorkerWatchdogService(
        IConfiguration configuration,
        IOptionsMonitor<WorkerOptions> workerOptions,
        IHubContext<NotificationHub> hubContext,
        IServiceScopeFactory scopeFactory,
        ILogger<WorkerWatchdogService> logger)
    {
        _configuration = configuration;
        _workerOptions = workerOptions;
        _hubContext = hubContext;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    private string ResolveHeartbeatFilePath()
    {
        string? configuredPath = _workerOptions.CurrentValue.HeartbeatPath;
        if (!string.IsNullOrWhiteSpace(configuredPath))
            return configuredPath;

        string dbPath = DocumentControl.Application.Common.AppPathResolver.ResolveDatabasePath(_configuration["Database:Path"]);
        string dir = Path.GetDirectoryName(dbPath) ?? AppContext.BaseDirectory;
        return Path.Combine(dir, "worker.heartbeat");
    }

    public bool IsWorkerAlive => _isWorkerAlive;
    public DateTime? LastHeartbeatUtc => _lastHeartbeatUtc;
    public int StuckQueueCount => _stuckQueueCount;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("WorkerWatchdogService started. Watching file: {HeartbeatPath}", ResolveHeartbeatFilePath());

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PerformHealthCheckAsync(stoppingToken);
                await PollQueueTransitionsAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in Worker watchdog health evaluation loop.");
            }

            try
            {
                await Task.Delay(1500, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollQueueTransitionsAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

            // 1. Packages: discover any new packages in queue
            var queuedPackages = await db.Packages
                .AsNoTracking()
                .Where(p => p.Status == PackageStatus.InQueue)
                .Select(p => new { p.PackageId, p.Name, p.Status, p.ErrorMessage })
                .ToListAsync(ct);

            foreach (var pkg in queuedPackages)
            {
                if (!_trackedPackages.ContainsKey(pkg.PackageId))
                {
                    _trackedPackages[pkg.PackageId] = (pkg.Status, pkg.ErrorMessage);
                }
            }

            // Check tracked packages for completion
            var trackedPkgIds = _trackedPackages.Keys.ToList();
            foreach (var pkgId in trackedPkgIds)
            {
                var pkg = await db.Packages
                    .AsNoTracking()
                    .Where(p => p.PackageId == pkgId)
                    .Select(p => new { p.PackageId, p.Name, p.Status, p.ErrorMessage })
                    .FirstOrDefaultAsync(ct);

                if (pkg is null)
                {
                    _trackedPackages.Remove(pkgId);
                    continue;
                }

                var prev = _trackedPackages[pkgId];
                if (pkg.Status != PackageStatus.InQueue)
                {
                    _logger.LogInformation(
                        "Package {PackageId} '{Name}' transitioned from {PrevStatus} to {NewStatus}",
                        pkg.PackageId, pkg.Name, prev.Status, pkg.Status);

                    await BroadcastPackageStatusAsync(pkg.PackageId, pkg.Name, pkg.Status, pkg.ErrorMessage, ct);
                    _trackedPackages.Remove(pkgId);
                }
                else if (pkg.ErrorMessage != prev.ErrorMessage)
                {
                    _trackedPackages[pkgId] = (pkg.Status, pkg.ErrorMessage);
                }
            }

            // 2. Versions: discover any new versions in processing
            var processingVersions = await db.Versions
                .AsNoTracking()
                .Where(v => v.Status == VersionStatus.Processing)
                .Select(v => new { v.Id, v.PackageId, v.Status, v.ErrorMessage, v.SequenceNumber, v.RawSourceName })
                .ToListAsync(ct);

            foreach (var ver in processingVersions)
            {
                if (!_trackedVersions.ContainsKey(ver.Id))
                {
                    _trackedVersions[ver.Id] = (ver.Status, ver.ErrorMessage);
                }
            }

            // Check tracked versions for completion
            var trackedVerIds = _trackedVersions.Keys.ToList();
            foreach (var verId in trackedVerIds)
            {
                var ver = await db.Versions
                    .AsNoTracking()
                    .Where(v => v.Id == verId)
                    .Select(v => new { v.Id, v.PackageId, v.Status, v.ErrorMessage, v.SequenceNumber, v.RawSourceName })
                    .FirstOrDefaultAsync(ct);

                if (ver is null)
                {
                    _trackedVersions.Remove(verId);
                    continue;
                }

                var prev = _trackedVersions[verId];
                if (ver.Status != VersionStatus.Processing)
                {
                    _logger.LogInformation(
                        "Version {VersionId} transitioned from {PrevStatus} to {NewStatus}",
                        ver.Id, prev.Status, ver.Status);

                    await BroadcastVersionStatusAsync(ver.Id, ver.PackageId, ver.Status, ver.ErrorMessage, ver.SequenceNumber, ver.RawSourceName, ct);
                    _trackedVersions.Remove(verId);
                }
                else if (ver.ErrorMessage != prev.ErrorMessage)
                {
                    _trackedVersions[verId] = (ver.Status, ver.ErrorMessage);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Graceful shutdown
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error polling queue status transitions.");
        }
    }

    public async Task BroadcastPackageStatusAsync(Guid packageId, string name, PackageStatus status, string? errorMessage, CancellationToken ct)
    {
        await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(
            NotificationHub.PackageStatusChanged,
            new
            {
                packageId,
                name,
                status = (int)status,
                errorMessage
            },
            ct);

        string? redactedError = status == PackageStatus.Error && !string.IsNullOrWhiteSpace(errorMessage)
            ? "Ошибка обработки комплекта"
            : null;

        await _hubContext.Clients.Group(NotificationHub.NonAdminsGroup).SendAsync(
            NotificationHub.PackageStatusChanged,
            new
            {
                packageId,
                name,
                status = (int)status,
                errorMessage = redactedError
            },
            ct);
    }

    public async Task BroadcastVersionStatusAsync(int id, Guid packageId, VersionStatus status, string? errorMessage, int sequenceNumber, string rawSourceName, CancellationToken ct)
    {
        await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(
            NotificationHub.VersionStatusChanged,
            new
            {
                id,
                formattedId = id.ToString("D6"),
                packageId,
                status = (int)status,
                errorMessage,
                sequenceNumber,
                rawSourceName
            },
            ct);

        string? redactedError = status == VersionStatus.Error && !string.IsNullOrWhiteSpace(errorMessage)
            ? "Ошибка обработки версии"
            : null;

        await _hubContext.Clients.Group(NotificationHub.NonAdminsGroup).SendAsync(
            NotificationHub.VersionStatusChanged,
            new
            {
                id,
                formattedId = id.ToString("D6"),
                packageId,
                status = (int)status,
                errorMessage = redactedError,
                sequenceNumber,
                rawSourceName
            },
            ct);
    }

    private async Task PerformHealthCheckAsync(CancellationToken ct)
    {
        bool alive = CheckHeartbeatFile();
        _isWorkerAlive = alive;

        // Check stuck queue if worker is down
        if (!alive)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
                _stuckQueueCount = await db.Packages
                    .AsNoTracking()
                    .CountAsync(p => p.Status == PackageStatus.InQueue, ct);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to query pending packages in watchdog check.");
            }
        }
        else
        {
            _stuckQueueCount = 0;
        }

        // Broadcast transition if changed
        if (_lastBroadcastedState != alive)
        {
            _lastBroadcastedState = alive;
            _logger.LogWarning("Worker status transition detected. IsAlive={IsAlive}", alive);

            await _hubContext.Clients.All.SendAsync(
                NotificationHub.WorkerHeartbeat,
                new { isRunning = alive },
                ct);

            if (alive)
            {
                await _hubContext.Clients.All.SendAsync(
                    NotificationHub.SystemAlert,
                    new
                    {
                        source = "Worker",
                        severity = "Success",
                        title = "Служба воркера активна",
                        message = "Фоновая служба обработки задач возобновила работу.",
                        timestamp = DateTime.UtcNow
                    },
                    ct);
            }
        }

        // Periodic alert for stuck tasks when worker is inactive
        if (!alive && _stuckQueueCount > 0)
        {
            if (DateTime.UtcNow - _lastQueueAlertTime > TimeSpan.FromSeconds(30))
            {
                _lastQueueAlertTime = DateTime.UtcNow;
                _logger.LogWarning("Worker is offline with {Count} packages stuck InQueue.", _stuckQueueCount);

                await _hubContext.Clients.All.SendAsync(
                    NotificationHub.SystemAlert,
                    new
                    {
                        source = "Worker",
                        severity = "Warning",
                        title = "Фоновая служба воркера не запущена",
                        message = $"В очереди ожидает {_stuckQueueCount} комплект(ов). Запустите службу воркера для обработки.",
                        timestamp = DateTime.UtcNow
                    },
                    ct);
            }
        }
    }

    private bool CheckHeartbeatFile()
    {
        string heartbeatFilePath = ResolveHeartbeatFilePath();
        if (!File.Exists(heartbeatFilePath))
        {
            return false;
        }

        try
        {
            var fileInfo = new FileInfo(heartbeatFilePath);
            var age = DateTime.UtcNow - fileInfo.LastWriteTimeUtc;
            if (age > TimeSpan.FromSeconds(8))
            {
                return false;
            }

            using var stream = new FileStream(heartbeatFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            if (root.TryGetProperty("TimestampUtc", out var tsProp) && tsProp.TryGetDateTime(out var ts))
            {
                _lastHeartbeatUtc = ts;
                return (DateTime.UtcNow - ts) <= TimeSpan.FromSeconds(8);
            }

            return true;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error reading worker heartbeat file.");
            return false;
        }
    }
}
