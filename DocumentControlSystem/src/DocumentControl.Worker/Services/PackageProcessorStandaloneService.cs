using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocumentControl.Worker.Services;

/// <summary>
/// Standalone version of PackageProcessorService (no SignalR dependency).
/// Runs in the Worker process; Web picks up status changes via DB polling or refresh.
/// </summary>
public sealed class PackageProcessorStandaloneService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PackageProcessorStandaloneService> _logger;
    private readonly IOptionsMonitor<WorkerOptions> _workerOptions;

    public PackageProcessorStandaloneService(
        IServiceScopeFactory scopeFactory,
        ILogger<PackageProcessorStandaloneService> logger,
        IOptionsMonitor<WorkerOptions> options)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _workerOptions = options;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Немедленно возвращаем управление хосту для параллельного старта служб
        await Task.Yield();
        _logger.LogInformation("PackageProcessor started");

        while (!ct.IsCancellationRequested)
        {
            try { await ProcessOnePendingPackageAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Package processor loop error"); }

            int pollingMs = Math.Max(100, _workerOptions.CurrentValue.PollingIntervalMs);
            await Task.Delay(pollingMs, ct);
        }
    }

    private async Task ProcessOnePendingPackageAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

        var package = await db.Packages
            .Where(p => p.Status == PackageStatus.InQueue)
            .OrderBy(p => p.CreatedAt)
            .FirstOrDefaultAsync(ct);

        if (package is null) return;

        _logger.LogInformation("Processing package {PackageId} Path={FolderPath}",
            package.PackageId, package.FolderPath);

        try
        {
            if (!Directory.Exists(package.FolderPath))
                throw new DirectoryNotFoundException($"Путь недоступен: {package.FolderPath}");

            // Проверка максимального размера папки комплекта
            int maxPackageSizeMb = _workerOptions.CurrentValue.MaxPackageSizeMb;
            if (maxPackageSizeMb > 0)
            {
                long totalBytes = GetDirectorySizeBytes(package.FolderPath);
                double totalMb = totalBytes / (1024.0 * 1024.0);
                if (totalMb > maxPackageSizeMb)
                {
                    throw new InvalidOperationException(
                        $"Превышен настроенный макс. размер комплекта ({maxPackageSizeMb} МБ). Текущий размер: {totalMb:F1} МБ.");
                }
            }

            await ValidateNestingAsync(db, package, ct);
            package.MarkAsRegistered();
            await db.SaveChangesAsync(ct);

            _logger.LogInformation("Package {PackageId} registered OK", package.PackageId);
        }
        catch (Exception ex)
        {
            package.MarkAsFailed(ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
            await db.SaveChangesAsync(ct);
            _logger.LogWarning("Package {PackageId} failed: {Reason}", package.PackageId, ex.Message);
        }
    }

    private static async Task ValidateNestingAsync(IApplicationDbContext db, DocumentPackage package, CancellationToken ct)
    {
        var allPackages = await db.Packages
            .Include(p => p.Versions)
            .AsNoTracking()
            .ToListAsync(ct);

        var validationResult = HierarchyValidationHelper.ValidatePackageRegistration(
            package.FolderPath, allPackages, package.PackageId);

        if (validationResult.IsFailure)
        {
            throw new InvalidOperationException(validationResult.Error);
        }
    }

    private static long GetDirectorySizeBytes(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }
}
