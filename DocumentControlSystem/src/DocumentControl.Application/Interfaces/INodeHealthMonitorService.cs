namespace DocumentControl.Application.Interfaces;

/// <summary>
/// Status of an individual Verifier edge node.
/// </summary>
public sealed class NodeHealthItem
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string BaseUrl { get; init; } = string.Empty;
    public bool IsEnabled { get; init; } = true;
    public bool IsOnline { get; init; }
    public long LatencyMs { get; init; }
    public DateTime? LastCheckUtc { get; init; }
    public string? ErrorMessage { get; init; }
    public int? HttpStatusCode { get; init; }
    public string? DiagnosticHint { get; init; }
}

/// <summary>
/// Aggregated health summary of all configured Verifier edge nodes.
/// </summary>
public sealed class NodesHealthSummary
{
    public int TotalConfigured { get; init; }
    public int ActiveCount { get; init; }
    public int OnlineCount { get; init; }
    public int OfflineCount { get; init; }
    public IReadOnlyList<NodeHealthItem> Nodes { get; init; } = Array.Empty<NodeHealthItem>();
}

/// <summary>
/// Service providing live health status of Verifier edge nodes.
/// </summary>
public interface INodeHealthMonitorService
{
    /// <summary>
    /// Gets the latest evaluated health summary across all nodes.
    /// </summary>
    NodesHealthSummary GetCurrentSummary();
}
