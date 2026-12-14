namespace DocumentControl.Application.Interfaces;

public record UserActionEvent(
    DateTime TimestampUtc,
    string Username,
    string Role,
    string Action,
    string? Target,
    string? Details,
    string? IpAddress,
    bool Success = true
);

public interface IUserActionAuditService
{
    Task LogAsync(
        string username,
        string role,
        string action,
        string? target = null,
        string? details = null,
        string? ipAddress = null,
        bool success = true,
        CancellationToken ct = default);

    Task<IReadOnlyList<UserActionEvent>> GetRecentEventsAsync(int limit = 500, CancellationToken ct = default);

    bool IsEnabled { get; }
    bool LogAdminActions { get; }
    string LogFilePath { get; }
    string LogDirectory { get; }
}
