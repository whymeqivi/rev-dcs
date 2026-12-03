using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DocumentControl.Verifier.Services;

public class NodeHeartbeatMonitor : BackgroundService
{
    private readonly IMasterConfigurator _masterConfigurator;
    private readonly ILogger<NodeHeartbeatMonitor> _logger;

    public NodeHeartbeatMonitor(IMasterConfigurator masterConfigurator, ILogger<NodeHeartbeatMonitor> logger)
    {
        _masterConfigurator = masterConfigurator;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            _logger.LogInformation("Heartbeat check started.");
            foreach (var nodeId in _masterConfigurator.GetNodes())
            {
                // In a real scenario, perform the heartbeat check here (e.g., ping).
                _logger.LogInformation("Checking node: {NodeId}", nodeId);
            }
            
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }
}
