namespace DocumentControl.Application.Interfaces;
using System.Data.Common;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Abstraction over an active database transaction for atomic domain + outbox commits.
/// </summary>
public interface IApplicationDbTransaction : IAsyncDisposable
{
    DbConnection Connection { get; }
    DbTransaction DbTransaction { get; }
    Task CommitAsync(CancellationToken ct = default);
    Task RollbackAsync(CancellationToken ct = default);
}

/// <summary>
/// Abstraction over EF Core DbContext used by Application layer.
/// Keeps Application layer independent of EF Core internals.
/// </summary>
public interface IApplicationDbContext
{
    DbSet<DocumentPackage> Packages { get; }
    DbSet<DocumentVersion> Versions { get; }
    DbSet<SyncOutboxEntry> SyncOutbox { get; }
    Task<int> SaveChangesAsync(CancellationToken ct = default);
    Task<IApplicationDbTransaction> BeginTransactionAsync(CancellationToken ct = default);
    void ClearChangeTracker();
}
