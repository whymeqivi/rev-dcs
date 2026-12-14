namespace DocumentControl.Application.Options;

/// <summary>
/// Security configuration loaded from appsettings.json → "Security" section.
/// </summary>
public sealed class SecurityOptions
{
    public const string SectionName = "Security";

    /// <summary>
    /// Whitelist of allowed path prefixes. Requests outside these roots are rejected.
    /// Example: ["Y:\\", "\\\\MYSERVER", "C:\\DocControl\\Data"]
    /// </summary>
    public string[] AllowedRoots { get; init; } = Array.Empty<string>();

    /// <summary>Maximum allowed length for any input path.</summary>
    public int MaxPathLength { get; init; } = 260;

    /// <summary>
    /// Allows running Web UI over plain HTTP in non-Development environments (and relaxing cookie SecurePolicy).
    /// Disabled by default for fail-fast TLS security.
    /// </summary>
    public bool AllowInsecureHttp { get; init; } = false;

    /// <summary>
    /// Trusted reverse-proxy IP addresses or CIDR ranges (e.g., "10.0.0.5", "172.16.0.0/12")
    /// allowed to supply X-Forwarded-For / X-Forwarded-Proto headers.
    /// </summary>
    public string[] TrustedProxies { get; init; } = Array.Empty<string>();
}
