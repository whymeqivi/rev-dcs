using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using DocumentControl.Application.Common;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocumentControl.Worker.Services;

/// <summary>
/// Standalone version of VersionProcessorService (no SignalR dependency).
/// </summary>
public sealed class VersionProcessorStandaloneService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<VersionProcessorStandaloneService> _logger;
    private readonly IPdfQrStampService _stampService;
    private readonly IOutputStorageService _outputStorage;
    private readonly ISyncOutboxService _outboxService;
    private readonly IOptionsMonitor<VerifierNodesOptions> _nodesOptions;
    private readonly int _pollingMs;
    private readonly int _maxVersionSizeMb;

    public VersionProcessorStandaloneService(
        IServiceScopeFactory scopeFactory,
        ILogger<VersionProcessorStandaloneService> logger,
        IOptions<WorkerOptions> options,
        IPdfQrStampService stampService,
        IOutputStorageService outputStorage,
        ISyncOutboxService outboxService,
        IOptionsMonitor<VerifierNodesOptions> nodesOptions)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _stampService = stampService;
        _outputStorage = outputStorage;
        _outboxService = outboxService;
        _nodesOptions = nodesOptions;
        _pollingMs = options.Value.PollingIntervalMs + 300;
        _maxVersionSizeMb = options.Value.MaxVersionSizeMb;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Немедленно возвращаем управление хосту, чтобы все сервисы (в т.ч. Heartbeat) стартовали параллельно
        await Task.Yield();
        _logger.LogInformation("VersionProcessor started");

        while (!ct.IsCancellationRequested)
        {
            try { await ProcessOneVersionAsync(ct); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _logger.LogError(ex, "Version processor loop error"); }

            await Task.Delay(_pollingMs, ct);
        }
    }

    private async Task ProcessOneVersionAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

        var version = await db.Versions
            .Where(v => v.Status == VersionStatus.Processing)
            .OrderBy(v => v.Id)
            .FirstOrDefaultAsync(ct);

        if (version is null) return;

        var package = await db.Packages
            .Include(p => p.Versions)
            .FirstOrDefaultAsync(p => p.PackageId == version.PackageId, ct);

        if (package is null)
        {
            version.MarkAsFailed("Родительский комплект не найден.");
            await db.SaveChangesAsync(ct);
            return;
        }

        // Если родительский комплект ещё находится в очереди воркера на регистрацию (InQueue) — откладываем обработку версии
        if (package.Status == PackageStatus.InQueue)
        {
            _logger.LogDebug(
                "Version {VersionId} processing postponed: parent package {PackageId} '{PackageName}' is still InQueue",
                version.Id, package.PackageId, package.Name);
            return;
        }

        // Если родительский комплект завершился с ошибкой (Error) — версия не может быть обработана и также переводится в ошибку
        if (package.Status == PackageStatus.Error)
        {
            string errorReason = $"Родительский комплект '{package.Name}' завершился с ошибкой: {package.ErrorMessage ?? "ошибка регистрации комплекта"}";
            version.MarkAsFailed(errorReason);
            await db.SaveChangesAsync(ct);
            _logger.LogWarning(
                "Version {VersionId} marked as failed because parent package {PackageId} is in Error state: {Reason}",
                version.Id, package.PackageId, package.ErrorMessage);
            return;
        }

        _logger.LogInformation("Processing version {VersionId} Source={Source}",
            version.Id, version.RawSourceName);

        string outputFolder = string.Empty;
        try
        {
            string sourcePath = Path.Combine(package.FolderPath, version.RawSourceName);
            bool isFolder = Directory.Exists(sourcePath);
            bool isFile = !isFolder && File.Exists(sourcePath);

            if (!isFolder && !isFile)
                throw new FileNotFoundException($"Не найден: {sourcePath}");

            // Защита на уровне воркера: версией может быть либо PDF-документ, либо папка с минимум 1 PDF-документом
            var targetValidation = FileReadinessHelper.ValidateVersionTarget(sourcePath);
            if (targetValidation.IsFailure)
                throw new InvalidOperationException(targetValidation.Error);

            version.SetIsFolder(isFolder);

            // Проверка максимального размера файла или папки версии
            if (_maxVersionSizeMb > 0)
            {
                long totalBytes = isFolder
                    ? GetDirectorySizeBytes(sourcePath)
                    : new FileInfo(sourcePath).Length;
                double totalMb = totalBytes / (1024.0 * 1024.0);

                if (totalMb > _maxVersionSizeMb)
                {
                    throw new InvalidOperationException(
                        $"Превышен настроенный макс. размер версии ({_maxVersionSizeMb} МБ). Текущий размер: {totalMb:F1} МБ.");
                }
            }

            if (isFile && IsFileLocked(sourcePath))
            {
                _logger.LogDebug("Version {VersionId} source is locked, retrying next cycle", version.Id);
                return; // retry next cycle
            }

            // Create output folder using IOutputStorageService (supports remote OutputRoot projection and local _output fallback)
            string versionFolderName = version.GenerateOutputFolderName(package.Name);
            outputFolder = _outputStorage.ResolveOutputVersionFolder(package.FolderPath, package.Name, versionFolderName);
            Directory.CreateDirectory(outputFolder);

            if (isFolder)
            {
                CopyAndStampDirectory(sourcePath, outputFolder, _stampService, version.FormattedId, package.Name, version.SequenceNumber);
            }
            else
            {
                Directory.CreateDirectory(outputFolder);
                string targetFilePath = Path.Combine(outputFolder, version.RawSourceName);
                CopyOrStampFile(sourcePath, targetFilePath, _stampService, version.FormattedId, package.Name, version.SequenceNumber, _logger);
            }

            try
            {
                var (hash, size) = ComputeArtifactInfo(outputFolder, version.RawSourceName, isFolder);
                version.SetFileArtifacts(hash, size);
            }
            catch (Exception artifactEx)
            {
                _logger.LogWarning(artifactEx, "Failed to compute artifact hash for version {VersionId}", version.Id);
            }

            package.PromoteVersionToActual(version.Id);
            await db.SaveChangesAsync(ct);

            _logger.LogInformation("Version {VersionId} processed OK → {OutputFolder}",
                version.Id, outputFolder);

            // Auto-Sync to Verifier Edge Nodes via Outbox
            try
            {
                var activeNodes = _nodesOptions.CurrentValue.GetActiveNodes().ToList();
                if (activeNodes.Count > 0)
                {
                    var syncItems = new List<SyncVersionItem>
                    {
                        new SyncVersionItem
                        {
                            Id = version.Id,
                            PackageName = package.Name,
                            SequenceNumber = version.SequenceNumber,
                            RawSourceName = version.RawSourceName,
                            IsFolder = version.IsFolder,
                            Status = 1, // Actual
                            PublishedAt = version.PublishedAt,
                            ObsoletedAt = null,
                            SupersededById = null,
                            FileHashSha256 = version.FileHashSha256,
                            FileSizeBytes = version.FileSizeBytes,
                            Note = version.Note
                        }
                    };

                    // Include any previous versions that became Obsolete or Canceled (preserving sequential SupersededById chain)
                    var validVersions = package.Versions
                        .Where(v => v.Status != VersionStatus.Error && v.Status != VersionStatus.Processing)
                        .OrderBy(v => v.SequenceNumber)
                        .ToList();

                    foreach (var prev in validVersions.Where(v => v.Id != version.Id &&
                                                                  (v.Status == VersionStatus.Obsolete || v.Status == VersionStatus.Canceled)))
                    {
                        var nextVer = validVersions.FirstOrDefault(v => v.SequenceNumber > prev.SequenceNumber);
                        syncItems.Add(new SyncVersionItem
                        {
                            Id = prev.Id,
                            PackageName = package.Name,
                            SequenceNumber = prev.SequenceNumber,
                            RawSourceName = prev.RawSourceName,
                            IsFolder = prev.IsFolder,
                            Status = prev.Status == VersionStatus.Canceled ? 4 : 2,
                            PublishedAt = prev.PublishedAt,
                            ObsoletedAt = prev.ObsoletedAt ?? DateTime.UtcNow,
                            SupersededById = nextVer?.Id ?? version.Id,
                            FileHashSha256 = prev.FileHashSha256,
                            FileSizeBytes = prev.FileSizeBytes,
                            Note = prev.Note
                        });
                    }

                    foreach (var node in activeNodes)
                    {
                        await _outboxService.EnqueueAsync(node.Id, syncItems, ct);
                        _logger.LogInformation(
                            "Enqueued sync batch ({Count} items) for Verifier node '{NodeName}' ({NodeId}).",
                            syncItems.Count, node.Name, node.Id);
                    }
                }
            }
            catch (Exception syncEx)
            {
                _logger.LogWarning(syncEx, "Failed to enqueue sync outbox records for version {VersionId}", version.Id);
            }
        }
        catch (Exception ex)
        {
            try
            {
                if (!string.IsNullOrEmpty(outputFolder) && Directory.Exists(outputFolder))
                    Directory.Delete(outputFolder, recursive: true);
            }
            catch (Exception cleanupEx)
            {
                _logger.LogWarning(cleanupEx, "Failed to cleanup partial output folder {Folder}", outputFolder);
            }

            package.MarkVersionAsFailed(version.Id, ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
            await db.SaveChangesAsync(ct);
            _logger.LogWarning("Version {VersionId} failed: {Reason}", version.Id, ex.Message);
        }
        finally
        {
            // Освобождаем память только когда вся очередь версий исчерпана.
            // Если в очереди есть ещё задачи — оставляем память до конца батча,
            // чтобы не тратить время на повторный prewarm GDI+/iText ресурсов.
            await TrimMemoryIfQueueEmptyAsync();
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr proc, int min, int max);

    /// <summary>
    /// Проверяет очередь версий и освобождает память только если она пуста.
    /// Если в очереди ещё есть задачи — оставляем память: это экономит время
    /// на повторный prewarm iText и GDI+ ресурсов между задачами батча.
    /// </summary>
    private async Task TrimMemoryIfQueueEmptyAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

            // CancellationToken.None: проверка нужна даже если хост завершается
            bool hasMoreVersions = await db.Versions
                .AnyAsync(v => v.Status == VersionStatus.Processing, CancellationToken.None);

            if (hasMoreVersions)
            {
                _logger.LogDebug("В очереди остаются задачи — рабочий пул памяти сохранён для ускорения следующего документа");
                return;
            }

            _logger.LogDebug("Очередь задач исчерпана. Выполняется освобождение памяти процесса...");
            TrimProcessMemory();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Не удалось проверить очередь перед освобождением памяти — освобождаем принудительно");
            TrimProcessMemory(); // Fallback: освобождаем в любом случае
        }
    }

    /// <summary>
    /// Принудительно освобождает неуправляемую и управляемую память (LOH) и возвращает рабочий набор физических страниц ОС Windows.
    /// </summary>
    private void TrimProcessMemory()
    {
        try
        {
            long memBefore = GC.GetTotalMemory(false) / (1024 * 1024);

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                using var proc = Process.GetCurrentProcess();
                SetProcessWorkingSetSize(proc.Handle, -1, -1);
            }

            long memAfter = GC.GetTotalMemory(false) / (1024 * 1024);
            _logger.LogDebug("Память процесса освобождена: куча .NET {Before} МБ → {After} МБ", memBefore, memAfter);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to trim process working set");
        }
    }

    private static bool IsFileLocked(string path)
    {
        try
        {
            // Открываем строго на чтение (FileAccess.Read, FileShare.Read), чтобы воркер
            // поддерживал Read-Only шары Источника (SourceRoot) и при этом ловил блокировку записи.
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException) { return true; }
    }

    private static void CopyOrStampFile(
        string srcFile,
        string dstFile,
        IPdfQrStampService stampService,
        string formattedId,
        string packageName,
        int sequenceNumber,
        ILogger? logger = null)
    {
        // Защита от копирования системных или остаточных файлов manifest.json
        if (Path.GetFileName(srcFile).Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? dir = Path.GetDirectoryName(dstFile);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        if (Path.GetExtension(srcFile).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
        {
            Result? result = null;
            const int maxAttempts = 3;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                result = stampService.StampPdf(new QrStampRequest(
                    SourceFilePath: srcFile,
                    DestinationFilePath: dstFile,
                    FormattedId: formattedId,
                    PackageName: packageName,
                    SequenceNumber: sequenceNumber
                ));

                if (result.IsSuccess)
                    break;

                if (attempt < maxAttempts)
                {
                    logger?.LogWarning(
                        "Попытка {Attempt}/{MaxAttempts} нанесения QR-кода на '{File}' не удалась: {Error}. Ожидание 1.5 сек перед повтором (возможно, файл ещё сохраняется)...",
                        attempt, maxAttempts, Path.GetFileName(srcFile), result.Error);
                    Thread.Sleep(1500);
                }
            }

            if (result == null || !result.IsSuccess)
            {
                throw new InvalidOperationException($"Ошибка нанесения QR-кода на '{Path.GetFileName(srcFile)}': {result?.Error}");
            }
        }
        else
        {
            File.Copy(srcFile, dstFile, overwrite: true);
        }
    }

    private static void CopyAndStampDirectory(
        string srcDir,
        string dstDir,
        IPdfQrStampService stampService,
        string formattedId,
        string packageName,
        int sequenceNumber,
        ILogger? logger = null)
    {
        Directory.CreateDirectory(dstDir);

        foreach (var file in Directory.GetFiles(srcDir))
        {
            string dstFile = Path.Combine(dstDir, Path.GetFileName(file));
            CopyOrStampFile(file, dstFile, stampService, formattedId, packageName, sequenceNumber, logger);
        }

        foreach (var subDir in Directory.GetDirectories(srcDir))
        {
            string dstSubDir = Path.Combine(dstDir, Path.GetFileName(subDir));
            CopyAndStampDirectory(subDir, dstSubDir, stampService, formattedId, packageName, sequenceNumber, logger);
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

    private static (string? Hash, long SizeBytes) ComputeArtifactInfo(string outputFolder, string rawSourceName, bool isFolder)
    {
        if (!isFolder)
        {
            string filePath = Path.Combine(outputFolder, rawSourceName);
            if (File.Exists(filePath))
            {
                var fi = new FileInfo(filePath);
                using var stream = File.OpenRead(filePath);
                using var sha = System.Security.Cryptography.SHA256.Create();
                byte[] hashBytes = sha.ComputeHash(stream);
                return (Convert.ToHexString(hashBytes).ToLowerInvariant(), fi.Length);
            }
        }
        else
        {
            // Для папок (альбомов из множества файлов) хэш не вычисляется во избежание неоднозначности.
            // Фиксируется только суммарный объем данных на диске.
            if (Directory.Exists(outputFolder))
            {
                long totalSize = GetDirectorySizeBytes(outputFolder);
                return (null, totalSize);
            }
        }
        return (null, 0);
    }
}
