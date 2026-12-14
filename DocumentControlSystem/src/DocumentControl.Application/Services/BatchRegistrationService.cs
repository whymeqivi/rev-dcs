namespace DocumentControl.Application.Services;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
/// Реализация сервиса пакетной регистрации.
/// Scoped — пересоздаётся на каждый HTTP-запрос вместе с IApplicationDbContext.
/// </summary>
public sealed class BatchRegistrationService : IBatchRegistrationService
{
    private readonly IApplicationDbContext _db;
    private readonly IPathValidator _validator;
    private readonly IPackageService _packageService;
    private readonly IVersionService _versionService;
    private readonly IOptionsMonitor<StorageOptions> _storageOptionsMonitor;
    private readonly IOptionsMonitor<FileMonitorOptions> _monitorOptionsMonitor;
    private readonly IOptionsMonitor<WorkerOptions> _workerOptionsMonitor;
    private readonly ILogger<BatchRegistrationService> _logger;

    private StorageOptions _storageOptions => _storageOptionsMonitor.CurrentValue;
    private FileMonitorOptions _monitorOptions => _monitorOptionsMonitor.CurrentValue;
    private WorkerOptions _workerOptions => _workerOptionsMonitor.CurrentValue;

    public BatchRegistrationService(
        IApplicationDbContext db,
        IPathValidator validator,
        IPackageService packageService,
        IVersionService versionService,
        IOptionsMonitor<StorageOptions> storageOptions,
        IOptionsMonitor<FileMonitorOptions> monitorOptions,
        IOptionsMonitor<WorkerOptions> workerOptions,
        ILogger<BatchRegistrationService> logger)
    {
        _db = db;
        _validator = validator;
        _packageService = packageService;
        _versionService = versionService;
        _storageOptionsMonitor = storageOptions;
        _monitorOptionsMonitor = monitorOptions;
        _workerOptionsMonitor = workerOptions;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<BatchPreviewResult> PreviewAsync(
        IReadOnlyList<BatchRequestItem> items,
        CancellationToken ct = default)
    {
        var previewItems = new List<BatchPreviewItem>(items.Count);

        // 1. Предварительная валидация путей и целей на диске (fail-fast без обращения к БД)
        var validatedItems = new List<(BatchRequestItem Item, string? CleanPath, string? EarlyFailGroupKey, string? EarlyFailMessage)>(items.Count);
        var allAncestorPaths = new HashSet<string>(StringComparer.Ordinal);
        var packageTargetPaths = new List<string>();

        foreach (var item in items)
        {
            var validation = _validator.Validate(item.FullPath);
            if (validation.IsFailure)
            {
                validatedItems.Add((item, null, item.FullPath, $"Путь недопустим: {validation.Error}"));
                continue;
            }

            string cleanPath = validation.Value!;

            if (item.Action == BatchActionType.RegisterPackage)
            {
                string? ruleError = ValidatePackagePathRules(cleanPath);
                if (ruleError is not null)
                {
                    validatedItems.Add((item, cleanPath, cleanPath, ruleError));
                    continue;
                }

                var targetCheck = FileReadinessHelper.ValidatePackageTarget(cleanPath);
                if (targetCheck.IsFailure)
                {
                    validatedItems.Add((item, cleanPath, cleanPath, targetCheck.Error));
                    continue;
                }

                allAncestorPaths.UnionWith(RegistrationPathCandidates.BuildAncestorAndSelfPaths(cleanPath));
                packageTargetPaths.Add(cleanPath);
                validatedItems.Add((item, cleanPath, null, null));
            }
            else
            {
                string trimmed = cleanPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string? parentDir = Path.GetDirectoryName(trimmed);
                string? ruleError = ValidateVersionPathRules(cleanPath, trimmed, parentDir);
                if (ruleError is not null)
                {
                    validatedItems.Add((item, cleanPath, parentDir ?? cleanPath, ruleError));
                    continue;
                }

                var targetCheck = FileReadinessHelper.ValidateVersionTarget(cleanPath);
                if (targetCheck.IsFailure)
                {
                    validatedItems.Add((item, cleanPath, parentDir ?? cleanPath, targetCheck.Error));
                    continue;
                }

                allAncestorPaths.UnionWith(RegistrationPathCandidates.BuildAncestorAndSelfPaths(cleanPath));
                validatedItems.Add((item, cleanPath, null, null));
            }
        }

        // 2. Индексная выборка ТОЛЬКО кандидатов комплектов с версиями (по IX_Packages_FolderPath),
        //    без загрузки всех 129K+ комплектов и 2M+ версий из БД
        List<DocumentPackage> candidatePackages = [];
        if (allAncestorPaths.Count > 0 || packageTargetPaths.Count > 0)
        {
            var candidateIds = await RegistrationPathCandidates.QueryAncestorAndSelfPackageIdsAsync(_db, allAncestorPaths, ct);
            if (packageTargetPaths.Count > 0)
            {
                var descIds = await RegistrationPathCandidates.QueryDescendantPackageIdsAsync(_db, packageTargetPaths, ct);
                candidateIds.UnionWith(descIds);
            }

            if (candidateIds.Count > 0)
            {
                candidatePackages = await _db.Packages
                    .AsNoTracking()
                    .Include(p => p.Versions)
                    .Where(p => candidateIds.Contains(p.PackageId))
                    .ToListAsync(ct);
            }
        }

        foreach (var entry in validatedItems)
        {
            if (entry.EarlyFailMessage is not null)
            {
                previewItems.Add(MakeFail(entry.Item, entry.EarlyFailGroupKey!, entry.EarlyFailMessage));
                continue;
            }

            if (entry.Item.Action == BatchActionType.RegisterPackage)
                PreviewRegisterPackage(entry.Item, entry.CleanPath!, candidatePackages, previewItems, ct);
            else
                PreviewAddVersion(entry.Item, entry.CleanPath!, items, candidatePackages, previewItems, ct);
        }

        var groupKeys = previewItems.Select(i => i.GroupKey).Distinct().ToList();
        var existingPackagesDict = candidatePackages
            .Where(p => groupKeys.Any(k => HierarchyValidationHelper.ArePathsEqual(k, p.FolderPath)))
            .GroupBy(p => p.FolderPath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Name, StringComparer.OrdinalIgnoreCase);

        var groups = previewItems
            .GroupBy(i => i.GroupKey)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                string groupLabel = existingPackagesDict.TryGetValue(g.Key, out var pkgName)
                    ? $"{pkgName}"
                    : (Path.GetFileName(g.Key.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) ?? g.Key);

                return new BatchPreviewGroup(
                    g.Key,
                    groupLabel,
                    g.ToList().AsReadOnly());
            })
            .ToList()
            .AsReadOnly();

        return new BatchPreviewResult(
            groups,
            previewItems.Count(i => i.Status == BatchItemPreviewStatus.WillSucceed),
            previewItems.Count(i => i.Status == BatchItemPreviewStatus.Warning),
            previewItems.Count(i => i.Status == BatchItemPreviewStatus.WillFail));
    }

    /// <inheritdoc />
    public async Task<BatchQueueResult> QueueAsync(
        IReadOnlyList<BatchRequestItem> items,
        CancellationToken ct = default)
    {
        int queued = 0;
        int skipped = 0;
        var messages = new List<string>();

        // Сначала регистрируем комплекты, затем добавляем версии
        var orderedItems = items
            .OrderBy(i => i.Action == BatchActionType.RegisterPackage ? 0 : 1)
            .ToList();

        foreach (var item in orderedItems)
        {
            Result result = item.Action == BatchActionType.RegisterPackage
                ? await _packageService.RegisterOrRetryAsync(item.FullPath, note: null, ct: ct)
                : await _versionService.RegisterNewVersionAsync(item.FullPath, note: null, ct: ct);

            if (result.IsSuccess)
            {
                queued++;
                _logger.LogInformation(
                    "Batch: {Action} поставлено в очередь → {Path}",
                    item.Action, item.FullPath);
            }
            else
            {
                skipped++;
                string name = Path.GetFileName(item.FullPath.TrimEnd(Path.DirectorySeparatorChar));
                messages.Add($"«{name}»: {result.Error}");
                _logger.LogDebug(
                    "Batch: пропущен {Path} — {Reason}",
                    item.FullPath, result.Error);
            }
        }

        return new BatchQueueResult(queued, skipped, messages.AsReadOnly());
    }


    private void PreviewRegisterPackage(
        BatchRequestItem item, string cleanPath,
        IReadOnlyList<DocumentPackage> allPackages,
        List<BatchPreviewItem> results, CancellationToken ct)
    {
        // 1. Проверка служебных папок выхода
        if (!string.IsNullOrWhiteSpace(_storageOptions.OutputRoot))
        {
            string outNorm = HierarchyValidationHelper.NormalizePath(_storageOptions.OutputRoot);
            if (HierarchyValidationHelper.ArePathsEqual(cleanPath, outNorm) ||
                HierarchyValidationHelper.IsSubpathOf(cleanPath, outNorm))
            {
                results.Add(MakeFail(item, cleanPath,
                    "Путь находится внутри целевой папки выхода (готовая документация) и не может быть зарегистрирован"));
                return;
            }
        }

        var segments = cleanPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(s => s.Equals("_output", StringComparison.OrdinalIgnoreCase)))
        {
            results.Add(MakeFail(item, cleanPath,
                "Папка '_output' является служебной и не может быть зарегистрирована"));
            return;
        }

        // 2. Проверка: корневая папка мониторинга / источника не может быть комплектом!
        if (!string.IsNullOrWhiteSpace(_monitorOptions.WatchPath) &&
            HierarchyValidationHelper.ArePathsEqual(cleanPath, _monitorOptions.WatchPath))
        {
            results.Add(MakeFail(item, cleanPath,
                "Корневая папка мониторинга не может быть зарегистрирована как отдельный комплект"));
            return;
        }
        if (!string.IsNullOrWhiteSpace(_storageOptions.SourceRoot) &&
            HierarchyValidationHelper.ArePathsEqual(cleanPath, _storageOptions.SourceRoot))
        {
            results.Add(MakeFail(item, cleanPath,
                "Корневая папка источника не может быть зарегистрирована как отдельный комплект"));
            return;
        }

        // 3. Проверка на дубликат в текущем батче (быстрый выход до дисковых операций!)
        bool duplicateInBatch = results.Any(r =>
            r.Action == BatchActionType.RegisterPackage
            && HierarchyValidationHelper.ArePathsEqual(r.FullPath, cleanPath));

        if (duplicateInBatch)
        {
            results.Add(new BatchPreviewItem(
                cleanPath, item.Action, BatchItemPreviewStatus.Warning,
                "Комплект уже выбран ранее в текущем списке — повтор будет пропущен",
                cleanPath));
            return;
        }

        // 4. Проверка существования в БД
        var existing = allPackages.FirstOrDefault(p => HierarchyValidationHelper.ArePathsEqual(p.FolderPath, cleanPath));

        if (existing is not null)
        {
            if (existing.Status == PackageStatus.Error)
            {
                results.Add(new BatchPreviewItem(
                    cleanPath, item.Action, BatchItemPreviewStatus.Warning,
                    "Комплект в состоянии ошибки — будет сброшен для повторной обработки",
                    cleanPath));
                return;
            }

            results.Add(new BatchPreviewItem(
                cleanPath, item.Action, BatchItemPreviewStatus.Warning,
                $"Комплект уже зарегистрирован (статус: «{existing.Status}») — повтор будет пропущен",
                cleanPath));
            return;
        }

        // 5. Валидация иерархии (вложенности в другие комплекты или версии)
        var hierarchyResult = HierarchyValidationHelper.ValidatePackageRegistration(cleanPath, allPackages);
        if (hierarchyResult.IsFailure)
        {
            results.Add(MakeFail(item, cleanPath, hierarchyResult.Error));
            return;
        }

        // 6. Проверка типа цели: комплектом может быть только папка
        var targetCheck = FileReadinessHelper.ValidatePackageTarget(cleanPath);
        if (targetCheck.IsFailure)
        {
            results.Add(MakeFail(item, cleanPath, targetCheck.Error));
            return;
        }

        // 7. Дисковые проверки (готовность и размер) только для валидного кандидата
        var readiness = FileReadinessHelper.EnsureSettledAndAvailable(cleanPath, 3);
        if (readiness.IsFailure)
        {
            results.Add(MakeFail(item, cleanPath, readiness.Error));
            return;
        }

        if (_workerOptions.MaxPackageSizeMb > 0 && Directory.Exists(cleanPath))
        {
            var (exceeded, mb) = CheckDirectorySize(cleanPath, _workerOptions.MaxPackageSizeMb, ct);
            if (exceeded)
            {
                results.Add(MakeFail(item, cleanPath,
                    $"Превышен макс. размер комплекта ({_workerOptions.MaxPackageSizeMb} МБ). Текущий: >{mb:F1} МБ."));
                return;
            }
        }

        results.Add(new BatchPreviewItem(
            cleanPath, item.Action, BatchItemPreviewStatus.WillSucceed,
            "Комплект будет зарегистрирован",
            cleanPath));
    }

    private void PreviewAddVersion(
        BatchRequestItem item, string cleanPath,
        IReadOnlyList<BatchRequestItem> allBatchItems,
        IReadOnlyList<DocumentPackage> allPackages,
        List<BatchPreviewItem> results, CancellationToken ct)
    {
        string rawSourceName = Path.GetFileName(cleanPath.TrimEnd(Path.DirectorySeparatorChar));
        string? parentDir = Path.GetDirectoryName(cleanPath.TrimEnd(Path.DirectorySeparatorChar));

        if (string.IsNullOrWhiteSpace(rawSourceName) || parentDir is null)
        {
            results.Add(MakeFail(item, cleanPath,
                "Не удалось определить имя файла или родительский каталог"));
            return;
        }

        // 1. Служебные папки
        if (rawSourceName.Equals("_output", StringComparison.OrdinalIgnoreCase))
        {
            results.Add(MakeFail(item, parentDir,
                "Папка '_output' является служебной и не может быть версией документа"));
            return;
        }

        if (!string.IsNullOrWhiteSpace(_storageOptions.OutputRoot))
        {
            string outNorm = HierarchyValidationHelper.NormalizePath(_storageOptions.OutputRoot);
            if (HierarchyValidationHelper.ArePathsEqual(cleanPath, outNorm) ||
                HierarchyValidationHelper.IsSubpathOf(cleanPath, outNorm))
            {
                results.Add(MakeFail(item, parentDir,
                    "Файл или папка находится внутри целевой папки выхода (готовая документация) и не может быть исходной версией"));
                return;
            }
        }

        var segments = cleanPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(s => s.Equals("_output", StringComparison.OrdinalIgnoreCase)))
        {
            results.Add(MakeFail(item, parentDir,
                "Файлы из служебной папки '_output' не могут быть зарегистрированы как версии документа"));
            return;
        }

        // 2. Дубликат в текущем батче (быстрый выход)
        bool duplicateInBatch = results.Any(r =>
            r.Action == BatchActionType.AddVersion
            && HierarchyValidationHelper.ArePathsEqual(r.FullPath, cleanPath));

        if (duplicateInBatch)
        {
            results.Add(new BatchPreviewItem(
                cleanPath, item.Action, BatchItemPreviewStatus.Warning,
                $"Файл «{rawSourceName}» уже выбран ранее в текущем пакете — дубликат будет пропущен",
                parentDir));
            return;
        }

        // 3. Проверка: не находится ли путь внутри уже зарегистрированной версии любого комплекта
        foreach (var pkg in allPackages)
        {
            if (pkg.Versions == null) continue;
            foreach (var ver in pkg.Versions.Where(v => v.Status != VersionStatus.Error))
            {
                string verPath = HierarchyValidationHelper.NormalizePath(Path.Combine(pkg.FolderPath, ver.RawSourceName));
                if (HierarchyValidationHelper.IsSubpathOf(cleanPath, verPath))
                {
                    results.Add(MakeFail(item, parentDir,
                        $"Путь находится внутри уже зарегистрированной папки версии '{ver.RawSourceName}' комплекта '{pkg.Name}'. " +
                        "Добавление версии внутри папки другой версии строго запрещено"));
                    return;
                }
            }
        }

        // 4. Поиск родительского комплекта
        var package = allPackages.FirstOrDefault(p => HierarchyValidationHelper.ArePathsEqual(p.FolderPath, parentDir));

        if (package is null)
        {
            // Проверяем: не регистрируется ли родительский комплект в этом же батче?
            var parentBeingRegisteredInBatch = allBatchItems.FirstOrDefault(i =>
                i.Action == BatchActionType.RegisterPackage &&
                HierarchyValidationHelper.ArePathsEqual(i.FullPath, parentDir));

            if (parentBeingRegisteredInBatch is not null)
            {
                // Комплект регистрируется в текущем батче! Проверяем тип и готовность версии
                var batchTargetCheck = FileReadinessHelper.ValidateVersionTarget(cleanPath);
                if (batchTargetCheck.IsFailure)
                {
                    results.Add(MakeFail(item, parentDir, batchTargetCheck.Error));
                    return;
                }

                var fileReadiness = FileReadinessHelper.EnsureSettledAndAvailable(cleanPath, 3);
                if (fileReadiness.IsFailure)
                {
                    results.Add(MakeFail(item, parentDir, fileReadiness.Error));
                    return;
                }

                if (_workerOptions.MaxVersionSizeMb > 0)
                {
                    bool isDir = Directory.Exists(cleanPath);
                    if (isDir)
                    {
                        var (exceeded, mb) = CheckDirectorySize(cleanPath, _workerOptions.MaxVersionSizeMb, ct);
                        if (exceeded)
                        {
                            results.Add(MakeFail(item, parentDir,
                                $"Превышен макс. размер версии ({_workerOptions.MaxVersionSizeMb} МБ). Текущий: >{mb:F1} МБ."));
                            return;
                        }
                    }
                    else if (File.Exists(cleanPath))
                    {
                        try
                        {
                            double mb = new FileInfo(cleanPath).Length / (1024.0 * 1024.0);
                            if (mb > _workerOptions.MaxVersionSizeMb)
                            {
                                results.Add(MakeFail(item, parentDir,
                                    $"Превышен макс. размер версии ({_workerOptions.MaxVersionSizeMb} МБ). Текущий: {mb:F1} МБ."));
                                return;
                            }
                        }
                        catch { }
                    }
                }

                int priorInBatchForParent = results.Count(r =>
                    r.Action == BatchActionType.AddVersion
                    && r.Status == BatchItemPreviewStatus.WillSucceed
                    && HierarchyValidationHelper.ArePathsEqual(r.GroupKey, parentDir));

                int nextSeqForNewPkg = 1 + priorInBatchForParent;
                string newPkgName = Path.GetFileName(parentDir.TrimEnd(Path.DirectorySeparatorChar));

                results.Add(new BatchPreviewItem(
                    cleanPath, item.Action, BatchItemPreviewStatus.WillSucceed,
                    $"Версия «{rawSourceName}» будет добавлена как v{nextSeqForNewPkg:D2} после регистрации комплекта «{newPkgName}»",
                    parentDir));
                return;
            }

            var containingPackage = allPackages.FirstOrDefault(p => HierarchyValidationHelper.IsSubpathOf(cleanPath, p.FolderPath));
            if (containingPackage is not null)
            {
                results.Add(MakeFail(item, parentDir,
                    $"Элемент «{rawSourceName}» находится во вложенном каталоге комплекта «{containingPackage.Name}». " +
                    $"Версии комплекта должны располагаться непосредственно в корневой папке комплекта «{containingPackage.FolderPath}»"));
                return;
            }

            results.Add(MakeFail(item, parentDir,
                $"Родительский комплект для «{rawSourceName}» не найден — сначала зарегистрируйте комплект"));
            return;
        }

        if (package.Status == PackageStatus.Error)
        {
            results.Add(new BatchPreviewItem(
                cleanPath, item.Action, BatchItemPreviewStatus.WillFail,
                $"Комплект «{package.Name}» находится в состоянии ошибки ({package.ErrorMessage ?? "ошибка"}) — версия будет пропущена",
                parentDir));
            return;
        }

        var existingValid = package.Versions?.FirstOrDefault(v =>
            v.RawSourceName.Equals(rawSourceName, StringComparison.OrdinalIgnoreCase)
            && v.Status != VersionStatus.Error);

        if (existingValid is not null)
        {
            results.Add(new BatchPreviewItem(
                cleanPath, item.Action, BatchItemPreviewStatus.Warning,
                $"Версия «{rawSourceName}» уже зарегистрирована как v{existingValid.SequenceNumber:D2} (статус: {existingValid.Status}) — будет пропущена",
                parentDir));
            return;
        }

        // 5. Проверяем тип цели версии (PDF или папка с >= 1 PDF), её готовность и размер
        var targetCheck = FileReadinessHelper.ValidateVersionTarget(cleanPath);
        if (targetCheck.IsFailure)
        {
            results.Add(MakeFail(item, parentDir, targetCheck.Error));
            return;
        }

        var readiness = FileReadinessHelper.EnsureSettledAndAvailable(cleanPath, 3);
        if (readiness.IsFailure)
        {
            results.Add(MakeFail(item, parentDir, readiness.Error));
            return;
        }

        if (_workerOptions.MaxVersionSizeMb > 0)
        {
            bool isDir = Directory.Exists(cleanPath);
            if (isDir)
            {
                var (exceeded, mb) = CheckDirectorySize(cleanPath, _workerOptions.MaxVersionSizeMb, ct);
                if (exceeded)
                {
                    results.Add(MakeFail(item, parentDir,
                        $"Превышен макс. размер версии ({_workerOptions.MaxVersionSizeMb} МБ). Текущий: >{mb:F1} МБ."));
                    return;
                }
            }
            else if (File.Exists(cleanPath))
            {
                try
                {
                    double mb = new FileInfo(cleanPath).Length / (1024.0 * 1024.0);
                    if (mb > _workerOptions.MaxVersionSizeMb)
                    {
                        results.Add(MakeFail(item, parentDir,
                            $"Превышен макс. размер версии ({_workerOptions.MaxVersionSizeMb} МБ). Текущий: {mb:F1} МБ."));
                        return;
                    }
                }
                catch { }
            }
        }

        // 6. Вычисляем следующий порядковый номер
        int priorInBatch = results.Count(r =>
            r.Action == BatchActionType.AddVersion
            && r.Status == BatchItemPreviewStatus.WillSucceed
            && HierarchyValidationHelper.ArePathsEqual(r.GroupKey, parentDir));

        int nextSeq = ((package.Versions ?? Enumerable.Empty<DocumentVersion>())
            .Where(v => v.Status != VersionStatus.Error)
            .Select(v => (int?)v.SequenceNumber)
            .Max() ?? 0) + 1 + priorInBatch;

        results.Add(new BatchPreviewItem(
            cleanPath, item.Action, BatchItemPreviewStatus.WillSucceed,
            $"Версия «{rawSourceName}» будет добавлена как v{nextSeq:D2} в комплект «{package.Name}»",
            parentDir));
    }

    private static (bool Exceeded, double Mb) CheckDirectorySize(string path, int maxMb, CancellationToken ct)
    {
        if (maxMb <= 0 || !Directory.Exists(path)) return (false, 0);
        try
        {
            long maxBytes = (long)maxMb * 1024 * 1024;
            long bytes = 0;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    bytes += new FileInfo(file).Length;
                    if (bytes > maxBytes)
                    {
                        return (true, bytes / (1024.0 * 1024.0));
                    }
                }
                catch { }
            }
            return (false, bytes / (1024.0 * 1024.0));
        }
        catch
        {
            return (false, 0);
        }
    }

    private string? ValidatePackagePathRules(string cleanPath)
    {
        if (!string.IsNullOrWhiteSpace(_storageOptions.OutputRoot))
        {
            string outNorm = HierarchyValidationHelper.NormalizePath(_storageOptions.OutputRoot);
            if (HierarchyValidationHelper.ArePathsEqual(cleanPath, outNorm) ||
                HierarchyValidationHelper.IsSubpathOf(cleanPath, outNorm))
            {
                return "Путь находится внутри целевой папки выхода (готовая документация) и не может быть зарегистрирован";
            }
        }

        var segments = cleanPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(s => s.Equals("_output", StringComparison.OrdinalIgnoreCase)))
        {
            return "Папка '_output' является служебной и не может быть зарегистрирована";
        }

        if (!string.IsNullOrWhiteSpace(_monitorOptions.WatchPath) &&
            HierarchyValidationHelper.ArePathsEqual(cleanPath, _monitorOptions.WatchPath))
        {
            return "Корневая папка мониторинга не может быть зарегистрирована как отдельный комплект";
        }

        if (!string.IsNullOrWhiteSpace(_storageOptions.SourceRoot) &&
            HierarchyValidationHelper.ArePathsEqual(cleanPath, _storageOptions.SourceRoot))
        {
            return "Корневая папка источника не может быть зарегистрирована как отдельный комплект";
        }

        return null;
    }

    private string? ValidateVersionPathRules(string cleanPath, string trimmedPath, string? parentDir)
    {
        string rawSourceName = Path.GetFileName(trimmedPath);
        if (string.IsNullOrWhiteSpace(rawSourceName) || parentDir is null)
        {
            return "Не удалось определить имя файла или родительский каталог";
        }

        if (rawSourceName.Equals("_output", StringComparison.OrdinalIgnoreCase))
        {
            return "Папка '_output' является служебной и не может быть версией документа";
        }

        if (!string.IsNullOrWhiteSpace(_storageOptions.OutputRoot))
        {
            string outNorm = HierarchyValidationHelper.NormalizePath(_storageOptions.OutputRoot);
            if (HierarchyValidationHelper.ArePathsEqual(cleanPath, outNorm) ||
                HierarchyValidationHelper.IsSubpathOf(cleanPath, outNorm))
            {
                return "Файл или папка находится внутри целевой папки выхода (готовая документация) и не может быть исходной версией";
            }
        }

        var segments = cleanPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(s => s.Equals("_output", StringComparison.OrdinalIgnoreCase)))
        {
            return "Файлы из служебной папки '_output' не могут быть зарегистрированы как версии документа";
        }

        return null;
    }

    private static BatchPreviewItem MakeFail(BatchRequestItem item, string groupKey, string message)
        => new(item.FullPath, item.Action, BatchItemPreviewStatus.WillFail, message, groupKey);
}
