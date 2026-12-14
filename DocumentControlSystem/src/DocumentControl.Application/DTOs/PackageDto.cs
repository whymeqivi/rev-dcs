namespace DocumentControl.Application.DTOs;
using DocumentControl.Domain.Enums;

/// <summary>Data Transfer Object for package data sent to the UI layer. Never exposes internal paths.</summary>
public sealed record PackageDto(
    Guid PackageId,
    string Name,
    PackageStatus Status,
    string? ErrorMessage,
    DateTime CreatedAt,
    DateTime? LastModifiedAt,
    IReadOnlyList<VersionDto> Versions,
    string? Note = null
);

public sealed record VersionDto(
    int Id,
    string FormattedId,
    int SequenceNumber,
    string RawSourceName,
    bool IsFolder,
    VersionStatus Status,
    string? ErrorMessage,
    DateTime PublishedAt,
    string? Note = null
);

/// <summary>Lightweight status DTO for real-time polling/SignalR events.</summary>
public sealed record PackageStatusDto(
    Guid PackageId,
    string Name,
    PackageStatus Status,
    string? ErrorMessage
);

/// <summary>Statistics for the dashboard.</summary>
public sealed record DashboardStatsDto(
    int TotalPackages,
    int ActivePackages,
    int InQueuePackages,
    int ErrorPackages,
    int TotalVersions,
    int ProcessingVersions
);

/// <summary>Paginated result and filter counters for the Packages registry page.</summary>
public sealed record PackageRegistryPageDto(
    IReadOnlyList<PackageDto> Items,
    int PageNumber,
    int PageSize,
    int TotalFilteredCount,
    int TotalCount,
    int ActiveCount,
    int NewCount,
    int QueueCount,
    int ErrorCount,
    int RevokedCount
)
{
    public int TotalPages => PageSize > 0 ? Math.Max(1, (int)Math.Ceiling((double)TotalFilteredCount / PageSize)) : 1;
}
