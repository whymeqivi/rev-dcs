namespace DocumentControl.Application.Interfaces;

public sealed record FileChangeEvent(
    string ChangeType,
    string FullPath,
    string? OldFullPath,
    DateTimeOffset DetectedAt
);

public interface IChangeTrackingService
{
    IReadOnlyList<FileChangeEvent> GetRecentChanges();
    void UpdateBufferSize(int newSize);
}
