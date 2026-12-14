namespace DocumentControl.Application.Services;
using System.Data.Common;
using DocumentControl.Application.Common;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

public sealed class VersionService : IVersionService
{
    private readonly IApplicationDbContext _db;
    private readonly IPathValidator _validator;
    private readonly IOptionsMonitor<StorageOptions> _storageOptionsMonitor;
    private readonly IOptionsMonitor<WorkerOptions> _workerOptionsMonitor;
    private readonly ILogger<VersionService> _logger;
    private readonly ISyncOutboxService? _outboxService;
    private readonly IOptionsMonitor<VerifierNodesOptions>? _nodesOptions;

    private StorageOptions _storageOptions => _storageOptionsMonitor.CurrentValue;
    private WorkerOptions _workerOptions => _workerOptionsMonitor.CurrentValue;

    public VersionService(
        IApplicationDbContext db,
        IPathValidator validator,
        IOptionsMonitor<StorageOptions> storageOptions,
        IOptionsMonitor<WorkerOptions> workerOptions,
        ILogger<VersionService> logger,
        ISyncOutboxService? outboxService = null,
        IOptionsMonitor<VerifierNodesOptions>? nodesOptions = null)
    {
        _db = db;
        _validator = validator;
        _storageOptionsMonitor = storageOptions;
        _workerOptionsMonitor = workerOptions;
        _logger = logger;
        _outboxService = outboxService;
        _nodesOptions = nodesOptions;
    }

    public async Task<Result> RegisterNewVersionAsync(string rawPath, string? note = null, CancellationToken ct = default)
    {
        // 1. Validate and normalize path
        var validationResult = _validator.Validate(rawPath);
        if (validationResult.IsFailure)
            return Result.Failure(validationResult.Error);

        string cleanPath = validationResult.Value!;

        // 2. Extract filename/foldername (the version's raw source name)
        string rawSourceName = Path.GetFileName(cleanPath.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(rawSourceName))
            return Result.Failure("Не удалось определить имя файла или папки из указанного пути.");

        // 3. System file and output folder guard
        if (rawSourceName.Equals("_output", StringComparison.OrdinalIgnoreCase))
            return Result.Failure("Папка '_output' является служебной и не может быть версией документа.");

        if (!string.IsNullOrWhiteSpace(_storageOptions.OutputRoot))
        {
            string outNorm = HierarchyValidationHelper.NormalizePath(_storageOptions.OutputRoot);
            if (HierarchyValidationHelper.ArePathsEqual(cleanPath, outNorm) ||
                HierarchyValidationHelper.IsSubpathOf(cleanPath, outNorm))
            {
                return Result.Failure("Указанный файл или папка находится внутри целевой папки выхода (готовая документация) и не может быть исходной версией.");
            }
        }

        var segments = cleanPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Any(s => s.Equals("_output", StringComparison.OrdinalIgnoreCase)))
        {
            return Result.Failure("Файлы из служебной папки '_output' не могут быть зарегистрированы как версии документа.");
        }

        // 4. Быстрая проверка типа цели на диске (до любых запросов к БД):
        //    либо существующий PDF-документ (.pdf), либо папка, содержащая >= 1 PDF-документ
        var targetCheck = FileReadinessHelper.ValidateVersionTarget(cleanPath);
        if (targetCheck.IsFailure)
        {
            return targetCheck;
        }

        // 5. Индексный поиск родительского комплекта и предков по IX_Packages_FolderPath (< 1 мс вместо загрузки 2M строк)
        var ancestorPaths = RegistrationPathCandidates.BuildAncestorAndSelfPaths(cleanPath);

        var candidateIds = await _db.Packages
            .AsNoTracking()
            .Where(p => ancestorPaths.Contains(p.FolderPath))
            .Select(p => p.PackageId)
            .ToListAsync(ct);

        List<DocumentControl.Domain.Entities.DocumentPackage> candidatePackages = candidateIds.Count == 0
            ? []
            : await _db.Packages
                .Include(p => p.Versions)
                .Where(p => candidateIds.Contains(p.PackageId))
                .ToListAsync(ct);

        var (hierarchyResult, package) = HierarchyValidationHelper.ValidateVersionRegistration(cleanPath, candidatePackages);
        if (hierarchyResult.IsFailure)
        {
            return hierarchyResult;
        }

        // 6. Проверка готовности: файл или папка версии должны быть полностью догружены и не модифицироваться >= 3 сек
        var readiness = FileReadinessHelper.EnsureSettledAndAvailable(cleanPath, 3);
        if (readiness.IsFailure)
        {
            return readiness;
        }

        bool isDir = Directory.Exists(cleanPath);
        if (_workerOptions.MaxVersionSizeMb > 0)
        {
            try
            {
                long maxBytes = (long)_workerOptions.MaxVersionSizeMb * 1024 * 1024;
                long bytes = 0;
                if (isDir)
                {
                    foreach (var file in Directory.EnumerateFiles(cleanPath, "*", SearchOption.AllDirectories))
                    {
                        if (ct.IsCancellationRequested) break;
                        bytes += new FileInfo(file).Length;
                        if (bytes > maxBytes)
                        {
                            double mbEx = bytes / (1024.0 * 1024.0);
                            return Result.Failure($"Превышен настроенный макс. размер версии ({_workerOptions.MaxVersionSizeMb} МБ). Текущий размер: >{mbEx:F1} МБ.");
                        }
                    }
                }
                else if (File.Exists(cleanPath))
                {
                    bytes = new FileInfo(cleanPath).Length;
                    if (bytes > maxBytes)
                    {
                        double mbEx = bytes / (1024.0 * 1024.0);
                        return Result.Failure($"Превышен настроенный макс. размер версии ({_workerOptions.MaxVersionSizeMb} МБ). Текущий размер: {mbEx:F1} МБ.");
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to compute version size for {Path}", cleanPath);
            }
        }

        // 6. Создаём версию с точным флагом isFolder
        var version = package!.CreateNewVersion(rawSourceName, isFolder: isDir);
        if (!string.IsNullOrWhiteSpace(note))
        {
            version.UpdateNote(note);
        }

        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Version queued for processing. Package={PackageId} SourceName={SourceName}",
            package.PackageId, rawSourceName);

        return Result.Success();
    }

    public async Task<Result> UpdateVersionNoteAsync(int versionId, string? note, CancellationToken ct = default)
    {
        var version = await _db.Versions.FirstOrDefaultAsync(v => v.Id == versionId, ct);
        if (version is null)
            return Result.Failure("Версия не найдена.");

        await using var tx = await _db.BeginTransactionAsync(ct);

        version.UpdateNote(note);
        await _db.SaveChangesAsync(ct);

        // Если версия уже обработана (Actual, Obsolete или Canceled) — ставим обновление в очередь синхронизации в той же транзакции
        await EnqueueVersionSyncIfPublishedAsync(version, tx.Connection, tx.DbTransaction, ct);

        await tx.CommitAsync(ct);
        return Result.Success();
    }

    public async Task<Result> CancelVersionAsync(int versionId, string? reasonNote = null, CancellationToken ct = default)
    {
        var version = await _db.Versions.FirstOrDefaultAsync(v => v.Id == versionId, ct);
        if (version is null)
            return Result.Failure("Версия не найдена.");

        if (version.Status == VersionStatus.Canceled)
            return Result.Success();

        if (version.Status != VersionStatus.Actual && version.Status != VersionStatus.Obsolete)
            return Result.Failure("Отозвать из производства можно только выпущенную версию (Готова или Устарела).");

        var package = await _db.Packages
            .Include(p => p.Versions)
            .FirstOrDefaultAsync(p => p.PackageId == version.PackageId, ct);

        if (package is null)
            return Result.Failure("Родительский комплект версии не найден.");

        await using var tx = await _db.BeginTransactionAsync(ct);

        package.CancelVersion(versionId);
        if (!string.IsNullOrWhiteSpace(reasonNote))
        {
            version.UpdateNote(reasonNote.Trim());
        }

        await _db.SaveChangesAsync(ct);

        await EnqueueVersionSyncIfPublishedAsync(version, tx.Connection, tx.DbTransaction, ct);

        await tx.CommitAsync(ct);

        _logger.LogInformation(
            "Version {VersionId} (#{FormattedId}) in package '{PackageName}' was CANCELED (withdrawn from production).",
            version.Id, version.FormattedId, package.Name);

        return Result.Success();
    }

    public async Task<Result> DeleteVersionAsync(int versionId, CancellationToken ct = default)
    {
        var version = await _db.Versions.FirstOrDefaultAsync(v => v.Id == versionId, ct);
        if (version is null)
            return Result.Failure("Версия не найдена.");

        if (version.Status == VersionStatus.Actual)
        {
            return Result.Failure(
                "Нельзя физически удалить действующую (Готовую) версию. Сначала отзовите её из производства (🛑 Отозвать).");
        }

        bool wasPublished = version.Status == VersionStatus.Obsolete || version.Status == VersionStatus.Canceled;

        await using var tx = await _db.BeginTransactionAsync(ct);

        if (wasPublished)
        {
            // L-9: Переводим удаляемую опубликованную версию на Verifier в терминальный статус Canceled (4)
            // в той же транзакции SQLite (Transactional Outbox), чтобы старый QR-штамп светился красным «Аннулирован».
            await EnqueueVersionSyncIfPublishedAsync(
                version,
                tx.Connection,
                tx.DbTransaction,
                ct,
                edgeStatusOverride: 4,
                obsoletedAtOverride: version.ObsoletedAt ?? DateTime.UtcNow);
        }

        _db.Versions.Remove(version);
        await _db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        _logger.LogInformation("Version {VersionId} (#{FormattedId}, Status={Status}) was physically deleted by Administrator.",
            version.Id, version.FormattedId, version.Status);

        return Result.Success();
    }

    private async Task EnqueueVersionSyncIfPublishedAsync(
        DocumentControl.Domain.Entities.DocumentVersion version,
        DbConnection connection,
        DbTransaction dbTransaction,
        CancellationToken ct,
        int? edgeStatusOverride = null,
        DateTime? obsoletedAtOverride = null)
    {
        if (_outboxService is null || _nodesOptions is null)
            return;

        if (!edgeStatusOverride.HasValue &&
            version.Status != VersionStatus.Actual &&
            version.Status != VersionStatus.Obsolete &&
            version.Status != VersionStatus.Canceled)
        {
            return;
        }

        var activeNodes = _nodesOptions.CurrentValue.GetActiveNodes().ToList();
        if (activeNodes.Count == 0)
            return;

        var package = await _db.Packages
            .Include(p => p.Versions)
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.PackageId == version.PackageId, ct);

        if (package is null)
            return;

        int edgeStatus = edgeStatusOverride ?? version.Status switch
        {
            VersionStatus.Actual   => 1,
            VersionStatus.Canceled => 4,
            _                      => 2
        };

        int? supersededById = null;
        if (edgeStatus == 2 || edgeStatus == 4)
        {
            var nextVer = package.Versions
                .Where(v => v.Id != version.Id &&
                            v.Status != VersionStatus.Error &&
                            v.Status != VersionStatus.Processing &&
                            v.SequenceNumber > version.SequenceNumber)
                .OrderBy(v => v.SequenceNumber)
                .FirstOrDefault();
            supersededById = nextVer?.Id;
        }

        var syncItems = new List<SyncVersionItem>
        {
            new SyncVersionItem
            {
                Id = version.Id,
                PackageName = package.Name,
                SequenceNumber = version.SequenceNumber,
                RawSourceName = version.RawSourceName,
                IsFolder = version.IsFolder,
                Status = edgeStatus,
                PublishedAt = version.PublishedAt,
                ObsoletedAt = obsoletedAtOverride ?? version.ObsoletedAt,
                SupersededById = supersededById,
                FileHashSha256 = version.FileHashSha256,
                FileSizeBytes = version.FileSizeBytes,
                Note = version.Note
            }
        };

        foreach (var node in activeNodes)
        {
            await _outboxService.EnqueueAsync(node.Id, syncItems, connection, dbTransaction, ct);
            _logger.LogInformation(
                "Enqueued sync update for Version {VersionId} (Status={EdgeStatus}) to Verifier node '{NodeName}' ({NodeId}).",
                version.Id, edgeStatus, node.Name, node.Id);
        }
    }
}
