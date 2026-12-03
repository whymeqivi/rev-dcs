namespace DocumentControl.Application.Interfaces;
using DocumentControl.Domain.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Abstraction over EF Core DbContext used by Application layer.
/// Keeps Application layer independent of EF Core internals.
/// </summary>
public interface IApplicationDbContext
{
    DbSet<DocumentPackage> Packages { get; }
    DbSet<DocumentVersion> Versions { get; }
    Task<int> SaveChangesAsync(CancellationToken ct = default);
}
