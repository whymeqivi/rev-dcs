using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace DocumentControl.Application.Configuration;

/// <summary>
/// Configuration for a single Verifier edge node.
/// Bound from nodes.json "VerifierNodes" array.
/// </summary>
public sealed class VerifierNodeConfig : IValidatableObject
{
    /// <summary>
    /// Unique identifier of the edge node (e.g. "edge-default", "edge-node-1").
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Human-readable display name for the edge node.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Base URL of the edge node (e.g. "http://127.0.0.1:5100").
    /// </summary>
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Dynamic route token for sync dispatch (/api/v1/sync-{RouteToken}).
    /// </summary>
    public string RouteToken { get; set; } = string.Empty;

    /// <summary>
    /// Dynamic route token for health checking (/api/v1/health-{HealthRouteToken}).
    /// </summary>
    public string HealthRouteToken { get; set; } = string.Empty;

    /// <summary>
    /// Indicates whether synchronization with this edge node is enabled.
    /// </summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>
    /// HTTP request timeout in seconds for this node (default 10).
    /// </summary>
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Effective safe timeout in seconds (clamps negative or zero values to 10s default).
    /// </summary>
    public int EffectiveTimeoutSeconds => TimeoutSeconds > 0 ? TimeoutSeconds : 10;

    /// <summary>
    /// Validates node configuration settings.
    /// </summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(Id))
        {
            yield return new ValidationResult("Node Id must not be empty.", new[] { nameof(Id) });
        }

        if (!string.IsNullOrEmpty(RouteToken) && !VerifierNodeUrlValidator.IsValidRouteTokenSegment(RouteToken))
        {
            yield return new ValidationResult(
                "RouteToken contains invalid characters (allowed: ASCII letters, digits, '_', '-', max 128).",
                new[] { nameof(RouteToken) });
        }

        if (!string.IsNullOrEmpty(HealthRouteToken) && !VerifierNodeUrlValidator.IsValidRouteTokenSegment(HealthRouteToken))
        {
            yield return new ValidationResult(
                "HealthRouteToken contains invalid characters (allowed: ASCII letters, digits, '_', '-', max 128).",
                new[] { nameof(HealthRouteToken) });
        }

        if (IsEnabled)
        {
            if (string.IsNullOrWhiteSpace(BaseUrl))
            {
                yield return new ValidationResult("BaseUrl must not be empty for an enabled node.", new[] { nameof(BaseUrl) });
            }
            else
            {
                var urlCheck = VerifierNodeUrlValidator.ValidateBaseUrl(BaseUrl, allowLoopback: true);
                if (!urlCheck.IsValid)
                {
                    yield return new ValidationResult(
                        urlCheck.ErrorMessage ?? $"BaseUrl '{BaseUrl}' is not a valid absolute HTTP or HTTPS URI.",
                        new[] { nameof(BaseUrl) });
                }
            }
        }
    }
}

/// <summary>
/// Root options representing the collection of configured Verifier edge nodes.
/// Loaded from nodes.json section "VerifierNodes".
/// </summary>
public sealed class VerifierNodesOptions : IValidatableObject
{
    /// <summary>
    /// Configuration section name ("VerifierNodes").
    /// </summary>
    public const string SectionName = "VerifierNodes";

    /// <summary>
    /// List of configured edge nodes.
    /// </summary>
    public List<VerifierNodeConfig> VerifierNodes { get; set; } = new();

    /// <summary>
    /// Delay in milliseconds between full resync batches to avoid saturating the edge node (default 25 ms).
    /// </summary>
    public int ResyncBatchDelayMs { get; set; } = 25;

    /// <summary>
    /// Allows loopback BaseUrl addresses (127.0.0.0/8, ::1, localhost) for newly added nodes in Production (M-10).
    /// Existing loopback nodes present in nodes.json at startup remain allowed for backward compatibility.
    /// </summary>
    public bool AllowLoopbackNodes { get; set; } = false;

    /// <summary>
    /// Normalized authorities of loopback nodes loaded from nodes.json at process startup (for backward compatibility).
    /// </summary>
    [JsonIgnore]
    public HashSet<string> StartupAllowedLoopbackAuthorities { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns only active (enabled) edge nodes (deduplicated by Id).
    /// </summary>
    public IEnumerable<VerifierNodeConfig> GetActiveNodes() =>
        VerifierNodes
            .Where(n => !string.IsNullOrWhiteSpace(n.Id))
            .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(n => n.IsEnabled);

    /// <summary>
    /// Finds an edge node by its ID (case-insensitive), or null if not found.
    /// </summary>
    public VerifierNodeConfig? GetNodeById(string id) =>
        VerifierNodes.FirstOrDefault(n => string.Equals(n.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Attempts to find an edge node by its ID.
    /// </summary>
    public bool TryGetNode(string id, out VerifierNodeConfig? node)
    {
        node = GetNodeById(id);
        return node != null;
    }

    /// <inheritdoc/>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var duplicateIds = VerifierNodes
            .Where(n => !string.IsNullOrWhiteSpace(n.Id))
            .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key);

        foreach (var dupId in duplicateIds)
        {
            yield return new ValidationResult(
                $"Обнаружен дубликат ID узла: '{dupId}'. Идентификаторы узлов должны быть уникальными.",
                new[] { nameof(VerifierNodes) });
        }

        var duplicateNames = VerifierNodes
            .Where(n => !string.IsNullOrWhiteSpace(n.Name))
            .GroupBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key);

        foreach (var dupName in duplicateNames)
        {
            yield return new ValidationResult(
                $"Обнаружен дубликат имени узла: '{dupName}'. Имена узлов должны быть уникальными.",
                new[] { nameof(VerifierNodes) });
        }
    }
}
