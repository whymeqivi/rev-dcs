namespace DocumentControl.Infrastructure.Persistence;
using DocumentControl.Application.Interfaces;
using DocumentControl.Domain.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// EF Core DbContext. Implements IApplicationDbContext to stay decoupled from Application layer.
/// </summary>
public sealed class AppDbContext : DbContext, IApplicationDbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<DocumentPackage> Packages => Set<DocumentPackage>();
    public DbSet<DocumentVersion> Versions => Set<DocumentVersion>();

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
    }
}
