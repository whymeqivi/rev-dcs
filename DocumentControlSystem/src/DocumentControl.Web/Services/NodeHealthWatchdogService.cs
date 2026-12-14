using System.Collections.Concurrent;
using System.Diagnostics;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Sync;
using DocumentControl.Web.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocumentControl.Web.Services;

/// <summary>
/// Master-initiated periodic watchdog that polls Verifier edge nodes via their dedicated HealthRouteToken.
/// Broadcasts live status updates and availability alerts to connected Web clients via SignalR.
/// </summary>
public sealed class NodeHealthWatchdogService : BackgroundService, INodeHealthMonitorService
{
    public const string NodeHealthChangedEvent = "nodeHealthChanged";
    public const string SyncV2UpgradeDiagnosticHint =
        "Узел недоступен или отклонил подпись протокола Sync v2. Убедитесь, что служба Verifier на этой ноде обновлена до актуальной версии, совпадают RouteToken/ключи и открыт доступ в Nginx";

    private readonly IOptionsMonitor<VerifierNodesOptions> _nodesOptions;
    private readonly IVerifierSyncClient _syncClient;
    private readonly IHubContext<NotificationHub> _hubContext;
    private readonly ILogger<NodeHealthWatchdogService> _logger;

    private readonly ConcurrentDictionary<string, NodeHealthItem> _statuses = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _previousOnlineState = new(StringComparer.OrdinalIgnoreCase);

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    public NodeHealthWatchdogService(
        IOptionsMonitor<VerifierNodesOptions> nodesOptions,
        IVerifierSyncClient syncClient,
        IHubContext<NotificationHub> hubContext,
        ILogger<NodeHealthWatchdogService> logger)
    {
        _nodesOptions = nodesOptions ?? throw new ArgumentNullException(nameof(nodesOptions));
        _syncClient = syncClient ?? throw new ArgumentNullException(nameof(syncClient));
        _hubContext = hubContext ?? throw new ArgumentNullException(nameof(hubContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public NodesHealthSummary GetCurrentSummary()
    {
        var configNodes = (_nodesOptions.CurrentValue.VerifierNodes ?? new List<VerifierNodeConfig>())
            .Where(n => !string.IsNullOrWhiteSpace(n.Id))
            .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        var items = new List<NodeHealthItem>();

        foreach (var c in configNodes)
        {
            if (_statuses.TryGetValue(c.Id, out var existing))
            {
                items.Add(existing);
            }
            else
            {
                items.Add(new NodeHealthItem
                {
                    Id = c.Id,
                    Name = c.Name,
                    BaseUrl = c.BaseUrl,
                    IsEnabled = c.IsEnabled,
                    IsOnline = false,
                    LatencyMs = 0,
                    LastCheckUtc = null,
                    ErrorMessage = c.IsEnabled ? "Ожидание первой проверки..." : "Узел отключен"
                });
            }
        }

        int total = configNodes.Count;
        int active = configNodes.Count(IsNodeConfiguredAndActive);
        int online = items.Count(i => i.IsEnabled && !IsUrlUnconfigured(i.BaseUrl) && i.IsOnline);
        int offline = active - online;

        return new NodesHealthSummary
        {
            TotalConfigured = total,
            ActiveCount = active,
            OnlineCount = online,
            OfflineCount = Math.Max(0, offline),
            Nodes = items
        };
    }

    private static bool IsUrlUnconfigured(string? baseUrl)
        => string.IsNullOrWhiteSpace(baseUrl) || baseUrl.Trim().Equals("none", StringComparison.OrdinalIgnoreCase);

    private static bool IsNodeConfiguredAndActive(VerifierNodeConfig n)
        => n.IsEnabled && !IsUrlUnconfigured(n.BaseUrl);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("NodeHealthWatchdogService started (Master-initiated polling every {Interval}s).", PollInterval.TotalSeconds);

        // Initial delay to let Web host finish startup
        await Task.Delay(1000, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAllNodesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error in NodeHealthWatchdogService polling cycle.");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _logger.LogInformation("NodeHealthWatchdogService stopped.");
    }

    private async Task PollAllNodesAsync(CancellationToken ct)
    {
        var nodes = (_nodesOptions.CurrentValue.VerifierNodes ?? new List<VerifierNodeConfig>())
            .Where(n => !string.IsNullOrWhiteSpace(n.Id))
            .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (nodes.Count == 0)
        {
            return;
        }

        foreach (var node in nodes)
        {
            if (ct.IsCancellationRequested) break;

            if (!node.IsEnabled || IsUrlUnconfigured(node.BaseUrl))
            {
                _statuses[node.Id] = new NodeHealthItem
                {
                    Id = node.Id,
                    Name = node.Name,
                    BaseUrl = node.BaseUrl,
                    IsEnabled = false,
                    IsOnline = false,
                    LatencyMs = 0,
                    LastCheckUtc = DateTime.UtcNow,
                    ErrorMessage = IsUrlUnconfigured(node.BaseUrl) ? "Адрес узла не настроен" : "Отключен в конфигурации"
                };
                continue;
            }

            if (string.IsNullOrWhiteSpace(node.BaseUrl) || string.IsNullOrWhiteSpace(node.HealthRouteToken))
            {
                _statuses[node.Id] = new NodeHealthItem
                {
                    Id = node.Id,
                    Name = node.Name,
                    BaseUrl = node.BaseUrl,
                    IsEnabled = true,
                    IsOnline = false,
                    LatencyMs = 0,
                    LastCheckUtc = DateTime.UtcNow,
                    ErrorMessage = "Не задан BaseUrl или HealthRouteToken"
                };
                continue;
            }

            var sw = Stopwatch.StartNew();
            bool isOnline = false;
            int? httpStatusCode = null;
            string? errorMessage = null;

            try
            {
                var probe = await _syncClient.CheckHealthDetailedAsync(
                    node.BaseUrl,
                    node.HealthRouteToken,
                    node.EffectiveTimeoutSeconds,
                    ct);
                isOnline = probe.IsOnline;
                httpStatusCode = probe.HttpStatusCode;
                errorMessage = probe.ErrorMessage;
            }
            catch (Exception ex)
            {
                isOnline = false;
                errorMessage = ex.Message;
            }
            finally
            {
                sw.Stop();
            }

            if (!isOnline)
            {
                if (httpStatusCode == 404)
                {
                    errorMessage = "HTTP 404 — узел недоступен или отклонил запрос (проверьте обновление Verifier до Sync v2, RouteToken и Nginx)";
                }
                else if (string.IsNullOrWhiteSpace(errorMessage))
                {
                    errorMessage = "Узел не ответил 200 OK (возможно, неверный токен, блокировка периметра или узел выключен)";
                }
            }

            var item = new NodeHealthItem
            {
                Id = node.Id,
                Name = node.Name,
                BaseUrl = node.BaseUrl,
                IsEnabled = true,
                IsOnline = isOnline,
                LatencyMs = sw.ElapsedMilliseconds,
                LastCheckUtc = DateTime.UtcNow,
                ErrorMessage = errorMessage,
                HttpStatusCode = httpStatusCode,
                DiagnosticHint = isOnline ? null : SyncV2UpgradeDiagnosticHint
            };

            _statuses[node.Id] = item;

            // Detect state transition and trigger alerts
            bool hadPreviousState = _previousOnlineState.TryGetValue(node.Id, out bool wasOnline);
            _previousOnlineState[node.Id] = isOnline;

            if (hadPreviousState)
            {
                if (wasOnline && !isOnline)
                {
                    _logger.LogWarning("Verifier node '{NodeId}' ({Name}) went OFFLINE. Error: {Error}", node.Id, node.Name, errorMessage);
                    await DispatchSystemAlertAsync(
                        severity: "Warning",
                        title: "Узел верификатора недоступен",
                        message: $"Связь с узлом '{node.Name}' ({node.BaseUrl}) потеряна. Проверьте состояние службы верификатора и Nginx.",
                        ct);
                }
                else if (!wasOnline && isOnline)
                {
                    _logger.LogInformation("Verifier node '{NodeId}' ({Name}) is back ONLINE ({Latency} ms).", node.Id, node.Name, sw.ElapsedMilliseconds);
                    await DispatchSystemAlertAsync(
                        severity: "Success",
                        title: "Связь с узлом восстановлена",
                        message: $"Узел '{node.Name}' ({node.BaseUrl}) снова в сети ({sw.ElapsedMilliseconds} мс).",
                        ct);
                }
            }
        }

        // Broadcast full summary to Admins and redacted summary ({ NodeName, IsOnline }) to NonAdmins
        var summary = GetCurrentSummary();
        await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(NodeHealthChangedEvent, summary, ct);
        await _hubContext.Clients.Group(NotificationHub.NonAdminsGroup).SendAsync(
            NodeHealthChangedEvent,
            NotificationHub.CreateRedactedNodeSummary(summary),
            ct);
    }

    private async Task DispatchSystemAlertAsync(string severity, string title, string message, CancellationToken ct)
    {
        try
        {
            await _hubContext.Clients.Group(NotificationHub.AdminsGroup).SendAsync(NotificationHub.SystemAlert, new
            {
                source = "VerifierNodes",
                severity,
                title,
                message,
                timestamp = DateTime.UtcNow
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to broadcast system alert via SignalR.");
        }
    }
}
