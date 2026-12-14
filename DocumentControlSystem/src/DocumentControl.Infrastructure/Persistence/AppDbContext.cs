namespace DocumentControl.Infrastructure.Persistence;
using System.Data.Common;
using System.Globalization;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

/// <summary>
/// EF Core DbContext. Implements IApplicationDbContext to stay decoupled from Application layer.
/// </summary>
public sealed class AppDbContext : DbContext, IApplicationDbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<DocumentPackage> Packages => Set<DocumentPackage>();
    public DbSet<DocumentVersion> Versions => Set<DocumentVersion>();
    public DbSet<SyncOutboxEntry> SyncOutbox => Set<SyncOutboxEntry>();

    public async Task<IApplicationDbTransaction> BeginTransactionAsync(CancellationToken ct = default)
    {
        var tx = await Database.BeginTransactionAsync(ct);
        return new EfApplicationDbTransaction(tx, Database.GetDbConnection());
    }

    public void ClearChangeTracker() => ChangeTracker.Clear();

    private sealed class EfApplicationDbTransaction : IApplicationDbTransaction
    {
        private readonly IDbContextTransaction _transaction;

        public EfApplicationDbTransaction(IDbContextTransaction transaction, DbConnection connection)
        {
            _transaction = transaction;
            Connection = connection;
            DbTransaction = transaction.GetDbTransaction();
        }

        public DbConnection Connection { get; }
        public DbTransaction DbTransaction { get; }

        public Task CommitAsync(CancellationToken ct = default) => _transaction.CommitAsync(ct);
        public Task RollbackAsync(CancellationToken ct = default) => _transaction.RollbackAsync(ct);
        public ValueTask DisposeAsync() => _transaction.DisposeAsync();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<DocumentPackage>(entity =>
        {
            entity.HasKey(p => p.PackageId);
            entity.Property(p => p.Name).IsRequired().HasMaxLength(500);
            entity.Property(p => p.FolderPath).IsRequired().HasMaxLength(1000);
            entity.Property(p => p.Status).IsRequired();
            entity.Property(p => p.Note).HasMaxLength(500);
            entity.Property(p => p.CreatedBy).HasMaxLength(100);
            entity.Property(p => p.ErrorMessage).HasMaxLength(500);

            // Индекс для высокопроизводительного извлечения пачек задач из очереди
            entity.HasIndex(p => new { p.Status, p.CreatedAt });

            // Индекс для быстрой постраничной сортировки реестра на больших объёмах
            entity.HasIndex(p => p.CreatedAt);

            // Уникальный индекс пути комплекта для гарантии невозможности дублирования в БД
            entity.HasIndex(p => p.FolderPath).IsUnique();

            // EF Core backing field mapping for the private _versions list
            entity.Navigation(p => p.Versions)
                .HasField("_versions")
                .UsePropertyAccessMode(PropertyAccessMode.Field);
        });

        modelBuilder.Entity<DocumentVersion>(entity =>
        {
            entity.HasKey(v => v.Id);
            entity.Property(v => v.Id).ValueGeneratedOnAdd();
            entity.Property(v => v.RawSourceName).IsRequired().HasMaxLength(500);
            entity.Property(v => v.Status).IsRequired();
            entity.Property(v => v.Note).HasMaxLength(500);
            entity.Property(v => v.FileHashSha256).HasMaxLength(64);
            entity.Property(v => v.CreatedBy).HasMaxLength(100);
            entity.Property(v => v.ErrorMessage).HasMaxLength(500);

            // Индекс для мгновенной выборки версий в очереди по первичному числовому ключу
            entity.HasIndex(v => new { v.Status, v.Id });

            // Покрывающий составной индекс для мгновенных проверок статусов версий внутри комплекта (2M+ записей)
            entity.HasIndex(v => new { v.PackageId, v.Status });

            // One package → many versions, cascade delete
            entity.HasOne<DocumentPackage>()
                .WithMany(p => p.Versions)
                .HasForeignKey(v => v.PackageId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        var utcIsoConverter = new ValueConverter<DateTime, string>(
            v => v.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            v => DateTime.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime());

        var nullableUtcIsoConverter = new ValueConverter<DateTime?, string?>(
            v => v.HasValue ? v.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : null,
            v => string.IsNullOrWhiteSpace(v) ? null : DateTime.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime());

        modelBuilder.Entity<SyncOutboxEntry>(entity =>
        {
            entity.ToTable("SyncOutbox");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).ValueGeneratedOnAdd();
            entity.Property(e => e.NodeId).IsRequired();
            entity.Property(e => e.PayloadJson).IsRequired();
            entity.Property(e => e.Status).HasConversion<int>().HasDefaultValue(OutboxEntryStatus.Pending).IsRequired();
            entity.Property(e => e.AttemptCount).HasDefaultValue(0).IsRequired();
            entity.Property(e => e.CreatedAt).HasConversion(utcIsoConverter).IsRequired();
            entity.Property(e => e.LastAttemptAt).HasConversion(nullableUtcIsoConverter);
            entity.Property(e => e.LastError);
            entity.Property(e => e.NextRetryAt).HasConversion(nullableUtcIsoConverter);

            entity.HasIndex(e => new { e.Status, e.Id })
                .HasDatabaseName("IX_SyncOutbox_Status");

            entity.HasIndex(e => new { e.Status, e.NodeId, e.NextRetryAt })
                .HasDatabaseName("IX_SyncOutbox_Status_NodeId_NextRetryAt");
        });
    }
}
