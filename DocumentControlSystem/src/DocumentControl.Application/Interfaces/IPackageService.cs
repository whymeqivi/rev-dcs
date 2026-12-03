namespace DocumentControl.Application.Interfaces;
using DocumentControl.Application.Common;
using DocumentControl.Application.DTOs;

public interface IPackageService
{
    /// <summary>Registers a new package or resets an existing error-state package.</summary>
    Task<Result> RegisterOrRetryAsync(string rawFolderPath, string? note = null, CancellationToken ct = default);

    Task<IReadOnlyList<PackageDto>> GetAllAsync(CancellationToken ct = default);

    Task<PackageRegistryPageDto> GetRegistryPageAsync(
        string? filter = null,
        string? search = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default);

    Task<DashboardStatsDto> GetStatsAsync(CancellationToken ct = default);

    /// <summary>Updates note/comment for a package (max 500 chars).</summary>
    Task<Result> UpdatePackageNoteAsync(Guid packageId, string? note, CancellationToken ct = default);
}
