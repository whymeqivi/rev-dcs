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
    private readonly string _heartbeatFilePath;
    private readonly int _intervalMs;
    private readonly ILogger<WorkerHeartbeatService> _logger;

    public WorkerHeartbeatService(
        IConfiguration configuration,
        IOptions<WorkerOptions> workerOptions,
        ILogger<WorkerHeartbeatService> logger)
    {
        _logger = logger;
        int intervalSec = workerOptions.Value.HeartbeatIntervalSeconds > 0 ? workerOptions.Value.HeartbeatIntervalSeconds : 3;
        _intervalMs = intervalSec * 1000;

        string? configuredPath = workerOptions.Value.HeartbeatPath;
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            _heartbeatFilePath = configuredPath;
        }
        else
        {
            string dbPath = DocumentControl.Application.Common.AppPathResolver.ResolveDatabasePath(configuration["Database:Path"]);
            string dir = Path.GetDirectoryName(dbPath) ?? AppContext.BaseDirectory;
            _heartbeatFilePath = Path.Combine(dir, "worker.heartbeat");
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("WorkerHeartbeatService started. Target file: {HeartbeatPath}", _heartbeatFilePath);

        string? targetDir = Path.GetDirectoryName(_heartbeatFilePath);
        if (!string.IsNullOrEmpty(targetDir) && !Directory.Exists(targetDir))
        {
            Directory.CreateDirectory(targetDir);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await WriteHeartbeatAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to write worker heartbeat file to {HeartbeatPath}", _heartbeatFilePath);
            }

            try
            {
                await Task.Delay(_intervalMs, stoppingToken);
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
            if (File.Exists(_heartbeatFilePath))
            {
                File.Delete(_heartbeatFilePath);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to remove heartbeat file during graceful shutdown.");
        }

        await base.StopAsync(cancellationToken);
    }

    private async Task WriteHeartbeatAsync(CancellationToken ct)
    {
        var heartbeatData = new
        {
            TimestampUtc = DateTime.UtcNow,
            ProcessId = Environment.ProcessId,
            MachineName = Environment.MachineName,
            Status = "Running"
        };

        string json = JsonSerializer.Serialize(heartbeatData);
        string tempPath = _heartbeatFilePath + ".tmp";

        // Самовосстановление: если администратор удалил не только файл, но и каталог — пересоздаём его.
        string? dir = Path.GetDirectoryName(_heartbeatFilePath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(tempPath, json, ct);
        File.Move(tempPath, _heartbeatFilePath, overwrite: true);
    }
}
