namespace DocumentControl.Worker.Services;

using System.Text.Json;
using DocumentControl.Application.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Periodically writes an atomic heartbeat file to inform external processes (Web UI, orchestrators)
/// that the Worker background engine is actively running and processing tasks.
/// </summary>
public sealed class WorkerHeartbeatService : BackgroundService
{
    private readonly IConfiguration _configuration;
    private readonly IOptionsMonitor<WorkerOptions> _workerOptions;
    private readonly ILogger<WorkerHeartbeatService> _logger;

    public WorkerHeartbeatService(
        IConfiguration configuration,
        IOptionsMonitor<WorkerOptions> workerOptions,
        ILogger<WorkerHeartbeatService> logger)
    {
        _configuration = configuration;
        _workerOptions = workerOptions;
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

    private int GetIntervalMs()
    {
        int intervalSec = _workerOptions.CurrentValue.HeartbeatIntervalSeconds > 0
            ? _workerOptions.CurrentValue.HeartbeatIntervalSeconds
            : 3;
        return intervalSec * 1000;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string initialPath = ResolveHeartbeatFilePath();
        _logger.LogInformation("WorkerHeartbeatService started. Target file: {HeartbeatPath}", initialPath);

        string? targetDir = Path.GetDirectoryName(initialPath);
        if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            string heartbeatFilePath = ResolveHeartbeatFilePath();
            try
            {
                await WriteHeartbeatAsync(heartbeatFilePath, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to write worker heartbeat file to {HeartbeatPath}", heartbeatFilePath);
            }

            try
            {
                await Task.Delay(GetIntervalMs(), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("WorkerHeartbeatService stopping. Cleaning up heartbeat file.");
        try
        {
            string heartbeatFilePath = ResolveHeartbeatFilePath();
            if (File.Exists(heartbeatFilePath))
            {
                File.Delete(heartbeatFilePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove heartbeat file during graceful shutdown.");
        }

        await base.StopAsync(cancellationToken);
    }

    private static async Task WriteHeartbeatAsync(string heartbeatFilePath, CancellationToken ct)
    {
        var heartbeatData = new
        {
            TimestampUtc = DateTime.UtcNow,
            ProcessId = Environment.ProcessId,
            MachineName = Environment.MachineName,
            Status = "Running"
        };

        string json = JsonSerializer.Serialize(heartbeatData);
        string tempPath = heartbeatFilePath + ".tmp";

        // Самовосстановление: если администратор удалил не только файл, но и каталог — пересоздаём его.
        string? dir = Path.GetDirectoryName(heartbeatFilePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(tempPath, json, ct);
        File.Move(tempPath, heartbeatFilePath, overwrite: true);
    }
}
