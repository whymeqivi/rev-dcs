using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocumentControl.Worker.Services;

/// <summary>
/// Очищает устаревшие записи с ошибками (комплекты и версии), старше ErrorTtlHours (по умолчанию 24 ч).
/// Запускается через 15 секунд после старта воркера, а затем каждый час.
/// </summary>
public sealed class CleanupService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CleanupService> _logger;
    private readonly int _ttlHours;

    public CleanupService(
        IServiceScopeFactory scopeFactory,
        ILogger<CleanupService> logger,
        IOptions<WorkerOptions> options)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _ttlHours = options.Value.ErrorTtlHours;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Первый запуск очистки вскоре после старта приложения (15 сек), чтобы очистить накопившиеся хвосты
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct);
            await RunCleanupAsync(ct);
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during initial cleanup");
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromHours(1), ct);
                await RunCleanupAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during cleanup");
            }
        }
    }

    private async Task RunCleanupAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

        var cutoff = DateTime.UtcNow.AddHours(-_ttlHours);

        // 1. Очистка устаревших ошибочных версий (старше ErrorTtlHours)
        var staleVersions = await db.Versions
            .Where(v => v.Status == Domain.Enums.VersionStatus.Error && v.PublishedAt < cutoff)
            .ToListAsync(ct);

        if (staleVersions.Count > 0)
        {
            db.Versions.RemoveRange(staleVersions);
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("Cleanup removed {Count} stale error versions older than {Hours}h", staleVersions.Count, _ttlHours);
        }

        // 2. Очистка устаревших ошибочных комплектов (старше ErrorTtlHours).
        // Комплект удаляется, если у него нет живых версий (Actual, Processing, Obsolete).
        var stalePackages = await db.Packages
            .Include(p => p.Versions)
            .Where(p => p.Status == Domain.Enums.PackageStatus.Error && p.CreatedAt < cutoff)
            .ToListAsync(ct);

        var packagesToDelete = stalePackages
            .Where(p => !p.Versions.Any(v => v.Status != Domain.Enums.VersionStatus.Error))
            .ToList();

        if (packagesToDelete.Count > 0)
        {
            foreach (var pkg in packagesToDelete)
            {
                var remainingVersions = pkg.Versions.ToList();
                if (remainingVersions.Count > 0)
                {
                    db.Versions.RemoveRange(remainingVersions);
                }
            }

            db.Packages.RemoveRange(packagesToDelete);
            await db.SaveChangesAsync(ct);
            _logger.LogInformation("Cleanup removed {Count} stale error packages older than {Hours}h", packagesToDelete.Count, _ttlHours);
        }
    }
}
