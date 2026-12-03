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
}
