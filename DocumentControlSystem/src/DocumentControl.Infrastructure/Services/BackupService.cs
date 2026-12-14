namespace DocumentControl.Infrastructure.Services;

using System.IO.Compression;
using System.Text;
using System.Text.Json;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Реализация сервиса горячего онлайн-резервного копирования SQLite (WAL) и конфигураций ЦУ.
///
/// ПАСПОРТ БЕЗОПАСНОСТИ:
/// - Онлайн-снимок SQLite выполняется через SqliteConnection.BackupDatabase без остановки Web и Worker.
/// - Zero-Trust (CWE-312): Приватный ключ Ed25519 (dcs_master.key) НИКОГДА не включается в веб-бэкапы.
/// - Защита от Path Traversal и Zip Slip (CWE-22): Строгая валидация имени файла архива и фиксированный
///   белый список восстанавливаемых конфигурационных файлов.
/// </summary>
public sealed class BackupService : IBackupService
{
    private const string ManifestEntryName = "backup_manifest.json";
    private const string DbEntryName = "document_control.db";
    private const string WebSettingsEntryName = "web_appsettings.json";
    private const string WorkerSettingsEntryName = "worker_appsettings.json";
    private const string NodesEntryName = "nodes.json";
    public const long MaxConfigJsonBytes = 5 * 1024 * 1024;
    private const long DefaultMaxDatabaseBytes = 1024L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly IConfiguration _configuration;
    private readonly ILogger<BackupService> _logger;
    private readonly string _dbPath;
    private readonly string _tempBackupRoot;
    private readonly long _maxDatabaseBytes;

    public string BackupDirectory { get; }

    public BackupService(
        IConfiguration configuration,
        ILogger<BackupService> logger)
    {
        _configuration = configuration;
        _logger = logger;

        string? configuredDir = configuration["Backup:Directory"];
        if (!string.IsNullOrWhiteSpace(configuredDir))
        {
            BackupDirectory = Path.GetFullPath(configuredDir);
        }
        else if (OperatingSystem.IsWindows())
        {
            BackupDirectory = @"C:\DocControl\Backups";
        }
        else
        {
            BackupDirectory = Directory.Exists("/var/lib/doccontrol")
                ? "/var/lib/doccontrol/backups"
                : Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "backups"));
        }

        Directory.CreateDirectory(BackupDirectory);
        _dbPath = ResolveDatabasePath(configuration);
        string dataDir = Path.GetDirectoryName(_dbPath) ?? AppPathResolver.GetSharedBaseRoot();
        _tempBackupRoot = Path.Combine(dataDir, "temp_backup");
        long maxDbMb = configuration.GetValue<long>("Backup:MaxDatabaseSizeMb", 1024);
        _maxDatabaseBytes = maxDbMb > 0 ? maxDbMb * 1024L * 1024L : DefaultMaxDatabaseBytes;
    }

    /// <inheritdoc/>
    public async Task<Result<BackupArchiveInfo>> CreateBackupAsync(string? label = null, CancellationToken ct = default)
    {
        KeyPermissionValidator.EnsureSecureDirectory(_tempBackupRoot);
        string tempDir = Path.Combine(_tempBackupRoot, "dcs_backup_" + Guid.NewGuid().ToString("N"));
        KeyPermissionValidator.EnsureSecureDirectory(tempDir);

        try
        {
            Directory.CreateDirectory(BackupDirectory);

            string tempDbPath = Path.Combine(tempDir, DbEntryName);
            int packagesCount = 0;
            int versionsCount = 0;

            // 1. Горячий онлайн-бэкап SQLite через Backup API (безопасно в режиме WAL)
            if (File.Exists(_dbPath))
            {
                var sourceCs = new SqliteConnectionStringBuilder
                {
                    DataSource = _dbPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Cache = SqliteCacheMode.Shared
                }.ToString();

                var destCs = new SqliteConnectionStringBuilder
                {
                    DataSource = tempDbPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false // Отключаем пул для временного файла, чтобы дескриптор освободился сразу
                }.ToString();

                await using (var sourceConn = new SqliteConnection(sourceCs))
                await using (var destConn = new SqliteConnection(destCs))
                {
                    await sourceConn.OpenAsync(ct);
                    await destConn.OpenAsync(ct);

                    sourceConn.BackupDatabase(destConn);

                    // Считаем статистику из консистентного снимка
                    packagesCount = await CountRowsSafeAsync(destConn, "Packages", ct);
                    versionsCount = await CountRowsSafeAsync(destConn, "Versions", ct);
                }
            }

            DateTime nowUtc = DateTime.UtcNow;
            string cleanLabel = string.IsNullOrWhiteSpace(label) ? string.Empty : label.Trim();
            if (cleanLabel.Length > 200)
                cleanLabel = cleanLabel[..200];

            // 2. Формируем манифест резервной копии
            var manifest = new BackupManifestDto
            {
                CreatedAtUtc = nowUtc,
                MachineName = Environment.MachineName,
                Label = string.IsNullOrEmpty(cleanLabel) ? null : cleanLabel,
                PackagesCount = packagesCount,
                VersionsCount = versionsCount,
                IncludesMasterKey = false
            };

            string baseFileName = $"dcs_backup_{nowUtc:yyyyMMdd_HHmmss}";
            string zipFileName = $"{baseFileName}.zip";
            string zipFullPath = Path.Combine(BackupDirectory, zipFileName);
            int counter = 1;
            while (File.Exists(zipFullPath))
            {
                zipFileName = $"{baseFileName}_{counter}.zip";
                zipFullPath = Path.Combine(BackupDirectory, zipFileName);
                counter++;
            }

            // 3. Упаковываем снимок БД и конфигурационные файлы (БЕЗ dcs_master.key!)
            using (var fs = new FileStream(zipFullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                if (File.Exists(tempDbPath))
                {
                    archive.CreateEntryFromFile(tempDbPath, DbEntryName, CompressionLevel.Optimal);
                }

                string? webSettingsPath = ResolveWebAppSettingsPath();
                if (!string.IsNullOrEmpty(webSettingsPath) && File.Exists(webSettingsPath))
                {
                    AddFileSharedToArchive(archive, webSettingsPath, WebSettingsEntryName);
                }

                string? workerSettingsPath = ResolveWorkerAppSettingsPath();
                if (!string.IsNullOrEmpty(workerSettingsPath) && File.Exists(workerSettingsPath))
                {
                    AddFileSharedToArchive(archive, workerSettingsPath, WorkerSettingsEntryName);
                }

                string? nodesPath = ResolveNodesConfigPath();
                if (!string.IsNullOrEmpty(nodesPath) && File.Exists(nodesPath))
                {
                    AddFileSharedToArchive(archive, nodesPath, NodesEntryName);
                }

                var manifestEntry = archive.CreateEntry(ManifestEntryName, CompressionLevel.Optimal);
                await using (var entryStream = manifestEntry.Open())
                {
                    byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
                    await entryStream.WriteAsync(jsonBytes, ct);
                }
            }

            var fileInfo = new FileInfo(zipFullPath);
            var archiveInfo = new BackupArchiveInfo(
                FileName: zipFileName,
                CreatedAtUtc: nowUtc,
                SizeBytes: fileInfo.Length,
                Label: manifest.Label,
                PackagesCount: packagesCount,
                VersionsCount: versionsCount,
                MachineName: manifest.MachineName);

            _logger.LogInformation(
                "Created hot online backup '{FileName}' ({Size} bytes, Packages={Packages}, Versions={Versions}).",
                zipFileName, fileInfo.Length, packagesCount, versionsCount);

            return Result<BackupArchiveInfo>.Success(archiveInfo);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create system backup.");
            return Result<BackupArchiveInfo>.Failure($"Ошибка создания резервной копии: {ex.Message}");
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
            catch
            {
                // Игнорируем ошибки очистки временной папки
            }
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<BackupArchiveInfo> ListBackups()
    {
        if (!Directory.Exists(BackupDirectory))
            return [];

        var results = new List<BackupArchiveInfo>();
        var files = new DirectoryInfo(BackupDirectory)
            .GetFiles("*.zip", SearchOption.TopDirectoryOnly)
            .OrderByDescending(f => f.CreationTimeUtc);

        foreach (var file in files)
        {
            BackupManifestDto? manifest = TryReadManifest(file.FullName);
            results.Add(new BackupArchiveInfo(
                FileName: file.Name,
                CreatedAtUtc: manifest?.CreatedAtUtc ?? file.CreationTimeUtc,
                SizeBytes: file.Length,
                Label: manifest?.Label,
                PackagesCount: manifest?.PackagesCount ?? 0,
                VersionsCount: manifest?.VersionsCount ?? 0,
                MachineName: manifest?.MachineName ?? Environment.MachineName));
        }

        return results
            .OrderByDescending(b => b.CreatedAtUtc)
            .ThenByDescending(b => b.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <inheritdoc/>
    public string GetBackupFilePath(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("Имя файла резервной копии не может быть пустым.", nameof(fileName));

        // Строгая защита от Path Traversal (CWE-22)
        if (fileName.Contains("..", StringComparison.Ordinal) ||
            fileName.IndexOfAny(['/', '\\', ':']) >= 0 ||
            Path.IsPathRooted(fileName) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Обнаружена попытка обхода пути (Path Traversal) в имени файла: '{fileName}'.",
                nameof(fileName));
        }

        if (!fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Недопустимое расширение файла '{fileName}'. Разрешены только архивы .zip.",
                nameof(fileName));
        }

        string rootFull = Path.GetFullPath(BackupDirectory)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        string targetFull = Path.GetFullPath(Path.Combine(BackupDirectory, fileName));
        if (!targetFull.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Целевой путь '{fileName}' выходит за пределы каталога резервных копий.",
                nameof(fileName));
        }

        if (!File.Exists(targetFull))
        {
            throw new FileNotFoundException($"Архив резервной копии '{fileName}' не найден.", targetFull);
        }

        return targetFull;
    }

    /// <inheritdoc/>
    public async Task<Result> RestoreSettingsFromBackupAsync(string fileName, CancellationToken ct = default)
    {
        string zipPath;
        try
        {
            zipPath = GetBackupFilePath(fileName);
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException)
        {
            return Result.Failure(ex.Message);
        }

        try
        {
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read);

            int restoredFiles = 0;

            // Восстанавливаем строго по белому списку имён и фиксированным целевым путям (защита от Zip Slip)
            var targets = new (string EntryName, string? DestinationPath)[]
            {
                (WebSettingsEntryName, ResolveWebAppSettingsPath()),
                (WorkerSettingsEntryName, ResolveWorkerAppSettingsPath()),
                (NodesEntryName, ResolveNodesConfigPath())
            };

            foreach (var (entryName, destPath) in targets)
            {
                if (string.IsNullOrWhiteSpace(destPath))
                    continue;

                var entry = archive.GetEntry(entryName);
                if (entry is null)
                    continue;

                // Защита от Zip Bomb (L-5): считаем реально распакованные байты из потока, не доверяя entry.Length
                byte[] jsonBytes;
                try
                {
                    jsonBytes = await ReadEntryBytesWithLimitAsync(entry, MaxConfigJsonBytes, ct);
                }
                catch (InvalidDataException)
                {
                    return Result.Failure($"Файл '{entryName}' в архиве превышает допустимый размер конфигурации.");
                }

                string jsonContent = Encoding.UTF8.GetString(jsonBytes);

                // Проверяем валидность JSON перед перезаписью
                using (JsonDocument.Parse(jsonContent))
                {
                    // Валидный JSON
                }

                string? dir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                await File.WriteAllTextAsync(destPath, jsonContent, Encoding.UTF8, ct);
                restoredFiles++;
            }

            if (restoredFiles == 0)
            {
                return Result.Failure("В выбранном архиве не найдено конфигурационных файлов для восстановления.");
            }

            _logger.LogInformation("Restored {Count} configuration files from backup '{FileName}'.", restoredFiles, fileName);
            return Result.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to restore settings from backup '{FileName}'.", fileName);
            return Result.Failure($"Ошибка восстановления настроек из архива: {ex.Message}");
        }
    }

    /// <inheritdoc/>
    public Result DeleteBackup(string fileName)
    {
        string zipPath;
        try
        {
            zipPath = GetBackupFilePath(fileName);
        }
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException)
        {
            return Result.Failure(ex.Message);
        }

        try
        {
            File.Delete(zipPath);
            _logger.LogInformation("Deleted backup archive '{FileName}'.", fileName);
            return Result.Success();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete backup '{FileName}'.", fileName);
            return Result.Failure($"Не удалось удалить архив резервной копии: {ex.Message}");
        }
    }

    private static void AddFileSharedToArchive(ZipArchive archive, string sourcePath, string entryName)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var sourceStream = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var entryStream = entry.Open();
        sourceStream.CopyTo(entryStream);
    }

    private static async Task<int> CountRowsSafeAsync(SqliteConnection conn, string tableName, CancellationToken ct)
    {
        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM {tableName};";
            var scalar = await cmd.ExecuteScalarAsync(ct);
            return scalar is not null && scalar != DBNull.Value ? Convert.ToInt32(scalar) : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static BackupManifestDto? TryReadManifest(string zipFullPath)
    {
        try
        {
            using var fs = new FileStream(zipFullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read);
            var entry = archive.GetEntry(ManifestEntryName);
            if (entry is null)
                return null;

            byte[] manifestBytes = ReadEntryBytesWithLimit(entry, MaxConfigJsonBytes);
            return JsonSerializer.Deserialize<BackupManifestDto>(manifestBytes, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Читает ZIP-запись с жёстким подсчётом реально распакованных байтов (защита от поддельного entry.Length / Zip Bomb).
    /// </summary>
    public static async Task<byte[]> ReadEntryBytesWithLimitAsync(ZipArchiveEntry entry, long maxBytes, CancellationToken ct = default)
    {
        await using var stream = entry.Open();
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        long totalRead = 0;

        while (true)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
            if (read == 0)
                break;

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidDataException(
                    $"Запись '{entry.FullName}' в архиве превышает допустимый лимит ({maxBytes} байт).");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    public static byte[] ReadEntryBytesWithLimit(ZipArchiveEntry entry, long maxBytes)
    {
        using var stream = entry.Open();
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        long totalRead = 0;

        while (true)
        {
            int read = stream.Read(buffer, 0, buffer.Length);
            if (read == 0)
                break;

            totalRead += read;
            if (totalRead > maxBytes)
            {
                throw new InvalidDataException(
                    $"Запись '{entry.FullName}' в архиве превышает допустимый лимит ({maxBytes} байт).");
            }

            ms.Write(buffer, 0, read);
        }

        return ms.ToArray();
    }

    public long MaxDatabaseBytes => _maxDatabaseBytes;

    private static string ResolveDatabasePath(IConfiguration config)
        => AppPathResolver.ResolveDatabasePath(config["Database:Path"]);

    private string? ResolveWebAppSettingsPath()
    {
        string? explicitPath = _configuration["Backup:WebAppSettingsPath"];
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        string? repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            string candidate = Path.Combine(repoRoot, "src", "DocumentControl.Web", "appsettings.json");
            if (File.Exists(candidate))
                return candidate;
        }

        string currentDirCandidate = Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json");
        if (File.Exists(currentDirCandidate))
            return currentDirCandidate;

        string baseDirCandidate = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        return baseDirCandidate;
    }

    private string? ResolveWorkerAppSettingsPath()
    {
        string? explicitPath = _configuration["Backup:WorkerAppSettingsPath"];
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        string? repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            string candidate = Path.Combine(repoRoot, "src", "DocumentControl.Worker", "appsettings.json");
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }

    private string? ResolveNodesConfigPath()
    {
        string? explicitPath = _configuration["Backup:NodesConfigPath"];
        if (!string.IsNullOrWhiteSpace(explicitPath))
            return Path.GetFullPath(explicitPath);

        string? repoRoot = FindRepoRoot();
        if (repoRoot is not null)
        {
            string candidate = Path.Combine(repoRoot, "src", "DocumentControl.Web", "nodes.json");
            if (File.Exists(candidate))
                return candidate;
        }

        string currentDirCandidate = Path.Combine(Directory.GetCurrentDirectory(), "nodes.json");
        if (File.Exists(currentDirCandidate))
            return currentDirCandidate;

        return Path.Combine(AppContext.BaseDirectory, "nodes.json");
    }

    private static string? FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "DocumentControlSystem.slnx")) ||
                File.Exists(Path.Combine(dir, "DocumentControlSystem.sln")) ||
                Directory.Exists(Path.Combine(dir, "src", "DocumentControl.Web")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }

        string cwd = Directory.GetCurrentDirectory();
        if (Directory.Exists(Path.Combine(cwd, "src", "DocumentControl.Web")))
            return cwd;

        string? parent = Path.GetDirectoryName(cwd);
        if (!string.IsNullOrEmpty(parent) && Directory.Exists(Path.Combine(parent, "DocumentControl.Web")))
            return Path.GetDirectoryName(parent);

        return null;
    }

    private sealed class BackupManifestDto
    {
        public DateTime CreatedAtUtc { get; set; }
        public string MachineName { get; set; } = string.Empty;
        public string? Label { get; set; }
        public int PackagesCount { get; set; }
        public int VersionsCount { get; set; }
        public bool IncludesMasterKey { get; set; }
    }
}
