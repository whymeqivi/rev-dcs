namespace DocumentControl.Application.Services;
using DocumentControl.Application.Common;
using DocumentControl.Application.DTOs;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Application service for package registration and querying.
/// Uses Result pattern for business errors.
/// </summary>
public sealed class PackageService : IPackageService
{
    private readonly IApplicationDbContext _db;
    private readonly IPathValidator _validator;
    private readonly IOptionsMonitor<StorageOptions> _storageOptionsMonitor;
    private readonly IOptionsMonitor<FileMonitorOptions> _monitorOptionsMonitor;
    private readonly IOptionsMonitor<WorkerOptions> _workerOptionsMonitor;
    private readonly ILogger<PackageService> _logger;

    private StorageOptions _storageOptions => _storageOptionsMonitor.CurrentValue;
    private FileMonitorOptions _monitorOptions => _monitorOptionsMonitor.CurrentValue;
    private WorkerOptions _workerOptions => _workerOptionsMonitor.CurrentValue;

    public PackageService(
        IApplicationDbContext db,
        IPathValidator validator,
        IOptionsMonitor<StorageOptions> storageOptions,
        IOptionsMonitor<FileMonitorOptions> monitorOptions,
        IOptionsMonitor<WorkerOptions> workerOptions,
        ILogger<PackageService> logger)
    {
        _db = db;
        _validator = validator;
        _storageOptionsMonitor = storageOptions;
        _monitorOptionsMonitor = monitorOptions;
        _workerOptionsMonitor = workerOptions;
        _logger = logger;
    }

    public async Task<Result> RegisterOrRetryAsync(string rawFolderPath, string? note = null, CancellationToken ct = default)
    {
        // Validate path first (whitelist, format, traversal check)
        var validationResult = _validator.Validate(rawFolderPath);
        if (validationResult.IsFailure)
            return Result.Failure(validationResult.Error);

        string cleanPath = validationResult.Value!;

        // Guard against registering inside Output folder or _output
        if (!string.IsNullOrWhiteSpace(_storageOptions.OutputRoot))
        {
            string outNorm = HierarchyValidationHelper.NormalizePath(_storageOptions.OutputRoot);
            if (HierarchyValidationHelper.ArePathsEqual(cleanPath, outNorm) ||
                HierarchyValidationHelper.IsSubpathOf(cleanPath, outNorm))
            {
                return Result.Failure("Указанный путь находится внутри целевой папки выхода (готовая документация) и не может быть зарегистрирован как исходный комплект.");
            }
        }

        var segments = cleanPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(s => s.Equals("_output", StringComparison.OrdinalIgnoreCase)))
        {
            return Result.Failure("Папка '_output' является служебной и не может быть зарегистрирована как комплект документов.");
        }

        // Проверка: корневая папка мониторинга / источника не может быть комплектом!
        if (!string.IsNullOrWhiteSpace(_monitorOptions.WatchPath) &&
            HierarchyValidationHelper.ArePathsEqual(cleanPath, _monitorOptions.WatchPath))
        {
            return Result.Failure("Корневая папка мониторинга не может быть зарегистрирована как отдельный комплект.");
        }
        if (!string.IsNullOrWhiteSpace(_storageOptions.SourceRoot) &&
            HierarchyValidationHelper.ArePathsEqual(cleanPath, _storageOptions.SourceRoot))
        {
            return Result.Failure("Корневая папка источника не может быть зарегистрирована как отдельный комплект.");
        }

        // 1. Быстрая проверка цели на диске (до любых запросов к БД):
        //    комплектом может быть только существующая папка (не отдельный файл и не несуществующий путь)
        var targetCheck = FileReadinessHelper.ValidatePackageTarget(cleanPath);
        if (targetCheck.IsFailure)
        {
            return targetCheck;
        }

        var ancestorAndSelfPaths = RegistrationPathCandidates.BuildAncestorAndSelfPaths(cleanPath);

        // 2. Индексная проверка точного совпадения в БД по IX_Packages_FolderPath
        var ancestorMatches = await _db.Packages
            .Where(p => ancestorAndSelfPaths.Contains(p.FolderPath))
            .ToListAsync(ct);

        var existing = ancestorMatches.FirstOrDefault(p =>
            HierarchyValidationHelper.ArePathsEqual(p.FolderPath, cleanPath));

        if (existing is not null)
        {
            // Idempotency: if error state, reset for retry
            if (existing.Status == PackageStatus.Error)
            {
                existing.ResetForRetry();
                if (!string.IsNullOrWhiteSpace(note))
                {
                    existing.UpdateNote(note);
                }
                await _db.SaveChangesAsync(ct);
                _logger.LogInformation("Package reset for retry. {PackageId} Path={FolderPath}",
                    existing.PackageId, cleanPath);
                return Result.Success();
            }

            string statusDescription = existing.Status switch
            {
                PackageStatus.InQueue => "уже ожидает в очереди на обработку воркером",
                PackageStatus.Registered => "уже зарегистрирован и ожидает запуска воркера",
                PackageStatus.Active => $"уже активен в реестре (ID: {existing.PackageId})",
                PackageStatus.Archived => "находится в архиве",
                _ => $"уже существует со статусом {existing.Status}"
            };

            _logger.LogInformation("Package already exists with status {Status}. {PackageId}",
                existing.Status, existing.PackageId);

            return Result.Failure($"Комплект по пути '{cleanPath}' {statusDescription}. Повторная отправка отклонена.");
        }

        // 3. Индексная проверка иерархии: загружаем с версиями ТОЛЬКО кандидатов конфликта (предков и вложенных потомков)
        var candidateIds = new HashSet<Guid>(ancestorMatches.Select(p => p.PackageId));
        var descendantIds = await RegistrationPathCandidates.QueryDescendantPackageIdsAsync(_db, [cleanPath], ct);
        candidateIds.UnionWith(descendantIds);

        List<DocumentPackage> candidatePackages = candidateIds.Count == 0
            ? []
            : await _db.Packages
                .Include(p => p.Versions)
                .AsNoTracking()
                .Where(p => candidateIds.Contains(p.PackageId))
                .ToListAsync(ct);

        var hierarchyResult = HierarchyValidationHelper.ValidatePackageRegistration(cleanPath, candidatePackages);
        if (hierarchyResult.IsFailure)
        {
            return hierarchyResult;
        }

        // 4. Проверка готовности: файлы в комплекте должны быть полностью догружены и не модифицироваться >= 3 сек
        var readiness = FileReadinessHelper.EnsureSettledAndAvailable(cleanPath, 3);
        if (readiness.IsFailure)
        {
            return readiness;
        }

        if (_workerOptions.MaxPackageSizeMb > 0 && Directory.Exists(cleanPath))
        {
            try
            {
                long maxBytes = (long)_workerOptions.MaxPackageSizeMb * 1024 * 1024;
                long bytes = 0;
                foreach (var file in Directory.EnumerateFiles(cleanPath, "*", SearchOption.AllDirectories))
                {
                    if (ct.IsCancellationRequested) break;
                    bytes += new FileInfo(file).Length;
                    if (bytes > maxBytes)
                    {
                        double mb = bytes / (1024.0 * 1024.0);
                        return Result.Failure($"Превышен настроенный макс. размер комплекта ({_workerOptions.MaxPackageSizeMb} МБ). Текущий размер: >{mb:F1} МБ.");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to compute package size for {Path}", cleanPath);
            }
        }

        // Determine name
        string name = DeriveNameFromPath(cleanPath);

        var package = new DocumentPackage(name, cleanPath);
        if (!string.IsNullOrWhiteSpace(note))
        {
            package.UpdateNote(note);
        }
        _db.Packages.Add(package);

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogWarning(ex, "Concurrent duplicate package insert prevented for path {FolderPath}", cleanPath);
            return Result.Failure($"Комплект по пути '{cleanPath}' уже обрабатывается параллельным запросом.");
        }

        _logger.LogInformation("Package registered. {PackageId} Name={Name} Path={FolderPath}",
            package.PackageId, name, cleanPath);

        return Result.Success();
    }

    public async Task<IReadOnlyList<PackageDto>> GetAllAsync(CancellationToken ct = default)
    {
        var packages = await _db.Packages
            .Include(p => p.Versions)
            .AsNoTracking()
            .OrderByDescending(p => p.CreatedAt)
            .ToListAsync(ct);

        return packages.Select(MapToDto).ToList();
    }

    public async Task<PackageRegistryPageDto> GetRegistryPageAsync(
        string? filter = null,
        string? search = null,
        int page = 1,
        int pageSize = 50,
        CancellationToken ct = default)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 10, 200);

        int errorPkgStatusCount = await _db.Packages.CountAsync(p => p.Status == PackageStatus.Error, ct);
        int allPackagesCount = await _db.Packages.CountAsync(ct);
        int totalCount = allPackagesCount - errorPkgStatusCount;
        int activeCount = await _db.Packages.CountAsync(p => p.Status == PackageStatus.Active, ct);
        int newCount = await _db.Packages.CountAsync(p => p.Status == PackageStatus.Registered, ct);

        var processingPkgIds = await _db.Versions
            .Where(v => v.Status == VersionStatus.Processing)
            .Select(v => v.PackageId)
            .Distinct()
            .ToListAsync(ct);

        int queueCount = processingPkgIds.Count == 0
            ? await _db.Packages.CountAsync(p => p.Status == PackageStatus.InQueue, ct)
            : await _db.Packages.CountAsync(p => p.Status == PackageStatus.InQueue || processingPkgIds.Contains(p.PackageId), ct);

        var errorVerPkgIds = await _db.Versions
            .Where(v => v.Status == VersionStatus.Error)
            .Select(v => v.PackageId)
            .Distinct()
            .ToListAsync(ct);

        int errorCount = errorVerPkgIds.Count == 0
            ? errorPkgStatusCount
            : await _db.Packages.CountAsync(p => p.Status == PackageStatus.Error || errorVerPkgIds.Contains(p.PackageId), ct);

        int revokedCount = await _db.Versions
            .Where(v => v.Status == VersionStatus.Canceled)
            .Select(v => v.PackageId)
            .Distinct()
            .CountAsync(ct);

        IQueryable<DocumentPackage> query = _db.Packages.AsNoTracking();

        query = filter switch
        {
            "error" => errorVerPkgIds.Count == 0
                ? query.Where(p => p.Status == PackageStatus.Error)
                : query.Where(p => p.Status == PackageStatus.Error || errorVerPkgIds.Contains(p.PackageId)),
            "active" => query.Where(p => p.Status == PackageStatus.Active),
            "new" => query.Where(p => p.Status == PackageStatus.Registered),
            "queue" => processingPkgIds.Count == 0
                ? query.Where(p => p.Status == PackageStatus.InQueue)
                : query.Where(p => p.Status == PackageStatus.InQueue || processingPkgIds.Contains(p.PackageId)),
            "revoked" or "canceled" => query.Where(p => p.Versions.Any(v => v.Status == VersionStatus.Canceled)),
            _ => query.Where(p => p.Status != PackageStatus.Error)
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            string term = search.Trim();
            string digitsCandidate = term.TrimStart('#').Trim();
            if (int.TryParse(digitsCandidate, out int parsedVersionId) && parsedVersionId > 0)
            {
                var versionPkgIds = await _db.Versions
                    .Where(v => v.Id == parsedVersionId)
                    .Select(v => v.PackageId)
                    .ToListAsync(ct);

                query = versionPkgIds.Count > 0
                    ? query.Where(p => versionPkgIds.Contains(p.PackageId) || EF.Functions.Like(p.Name, $"%{term}%"))
                    : query.Where(p => EF.Functions.Like(p.Name, $"%{term}%"));
            }
            else
            {
                query = query.Where(p => EF.Functions.Like(p.Name, $"%{term}%"));
            }
        }

        int totalFiltered = await query.CountAsync(ct);
        int totalPages = Math.Max(1, (int)Math.Ceiling((double)totalFiltered / pageSize));
        if (page > totalPages)
            page = totalPages;

        var pageIds = await query
            .OrderByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.PackageId)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(p => p.PackageId)
            .ToListAsync(ct);

        List<PackageDto> items = [];
        if (pageIds.Count > 0)
        {
            var pageEntities = await _db.Packages
                .Include(p => p.Versions)
                .AsNoTracking()
                .Where(p => pageIds.Contains(p.PackageId))
                .ToListAsync(ct);

            var byId = pageEntities.ToDictionary(p => p.PackageId);
            items = pageIds
                .Where(byId.ContainsKey)
                .Select(id => MapToDto(byId[id]))
                .ToList();
        }

        return new PackageRegistryPageDto(
            Items: items,
            PageNumber: page,
            PageSize: pageSize,
            TotalFilteredCount: totalFiltered,
            TotalCount: totalCount,
            ActiveCount: activeCount,
            NewCount: newCount,
            QueueCount: queueCount,
            ErrorCount: errorCount,
            RevokedCount: revokedCount);
    }

    public async Task<DashboardStatsDto> GetStatsAsync(CancellationToken ct = default)
    {
        int allPackages = await _db.Packages.CountAsync(ct);
        int errorPkgStatus = await _db.Packages.CountAsync(p => p.Status == PackageStatus.Error, ct);
        int activePackages = await _db.Packages.CountAsync(p => p.Status == PackageStatus.Active, ct);

        var processingPkgIds = await _db.Versions
            .Where(v => v.Status == VersionStatus.Processing)
            .Select(v => v.PackageId)
            .Distinct()
            .ToListAsync(ct);

        int inQueuePackages = processingPkgIds.Count == 0
            ? await _db.Packages.CountAsync(p => p.Status == PackageStatus.InQueue, ct)
            : await _db.Packages.CountAsync(p => p.Status == PackageStatus.InQueue || processingPkgIds.Contains(p.PackageId), ct);

        var errorVerPkgIds = await _db.Versions
            .Where(v => v.Status == VersionStatus.Error)
            .Select(v => v.PackageId)
            .Distinct()
            .ToListAsync(ct);

        int errorPackages = errorVerPkgIds.Count == 0
            ? errorPkgStatus
            : await _db.Packages.CountAsync(p => p.Status == PackageStatus.Error || errorVerPkgIds.Contains(p.PackageId), ct);

        int allVersions = await _db.Versions.CountAsync(ct);
        int errorVersions = await _db.Versions.CountAsync(v => v.Status == VersionStatus.Error, ct);
        int processingVersions = await _db.Versions.CountAsync(v => v.Status == VersionStatus.Processing, ct);

        return new DashboardStatsDto(
            TotalPackages: allPackages - errorPkgStatus,
            ActivePackages: activePackages,
            InQueuePackages: inQueuePackages,
            ErrorPackages: errorPackages,
            TotalVersions: allVersions - errorVersions,
            ProcessingVersions: processingVersions
        );
    }

    public async Task<Result> UpdatePackageNoteAsync(Guid packageId, string? note, CancellationToken ct = default)
    {
        var package = await _db.Packages.FirstOrDefaultAsync(p => p.PackageId == packageId, ct);
        if (package is null)
            return Result.Failure("Комплект не найден.");

        package.UpdateNote(note);
        await _db.SaveChangesAsync(ct);
        return Result.Success();
    }

    private static PackageDto MapToDto(DocumentPackage p) => new(
        PackageId: p.PackageId,
        Name: p.Name,
        Status: p.Status,
        ErrorMessage: p.ErrorMessage,
        CreatedAt: p.CreatedAt,
        LastModifiedAt: p.LastModifiedAt,
        Note: p.Note,
        Versions: p.Versions
            .OrderByDescending(v => v.SequenceNumber)
            .Select(v => new VersionDto(
                Id: v.Id,
                FormattedId: v.GetFormattedId(),
                SequenceNumber: v.SequenceNumber,
                RawSourceName: v.RawSourceName,
                IsFolder: v.IsFolder,
                Status: v.Status,
                ErrorMessage: v.ErrorMessage,
                PublishedAt: v.PublishedAt,
                Note: v.Note))
            .ToList()
    );

    private static string DeriveNameFromPath(string path)
    {
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        return string.IsNullOrEmpty(name) ? "Без имени" : name;
    }
}
