namespace DocumentControl.Application.Interfaces;

using DocumentControl.Application.Common;

/// <summary>
/// Метаданные архива резервной копии Центра Управления.
/// </summary>
public sealed record BackupArchiveInfo(
    string FileName,
    DateTime CreatedAtUtc,
    long SizeBytes,
    string? Label,
    int PackagesCount,
    int VersionsCount,
    string MachineName);

/// <summary>
/// Сервис горячего резервного копирования базы данных SQLite (WAL) и прикладных настроек ЦУ.
/// В соответствии с политикой Zero-Trust веб-бэкапы НИКОГДА не включают приватный ключ dcs_master.key.
/// </summary>
public interface IBackupService
{
    /// <summary>Каталог хранения архивов резервных копий.</summary>
    string BackupDirectory { get; }

    /// <summary>
    /// Создаёт консистентный онлайн-бэкап БД SQLite (через SqliteConnection.BackupDatabase)
    /// и конфигурационных файлов (web_appsettings.json, worker_appsettings.json, nodes.json) в ZIP-архив.
    /// Приватный ключ dcs_master.key в архив НЕ включается.
    /// </summary>
    Task<Result<BackupArchiveInfo>> CreateBackupAsync(string? label = null, CancellationToken ct = default);

    /// <summary>
    /// Возвращает список доступных ZIP-архивов резервных копий, отсортированный от новых к старым.
    /// </summary>
    IReadOnlyList<BackupArchiveInfo> ListBackups();

    /// <summary>
    /// Возвращает проверенный абсолютный путь к файлу архива резервной копии.
    /// Выбрасывает ArgumentException при любой попытке Path Traversal (CWE-22) или неверном расширении,
    /// и FileNotFoundException, если архив не найден.
    /// </summary>
    string GetBackupFilePath(string fileName);

    /// <summary>
    /// Восстанавливает прикладные конфигурационные файлы (web_appsettings.json, worker_appsettings.json, nodes.json)
    /// из выбранного архива резервной копии (с защитой от Path Traversal и Zip Slip).
    /// </summary>
    Task<Result> RestoreSettingsFromBackupAsync(string fileName, CancellationToken ct = default);

    /// <summary>
    /// Удаляет архив резервной копии по имени файла (с защитой от Path Traversal CWE-22).
    /// </summary>
    Result DeleteBackup(string fileName);
}
