namespace DocumentControl.Verifier.Data;

/// <summary>
/// EF Core entity — представляет одну строку таблицы PublicVersions.
/// 
/// ПАСПОРТ КЛАССА:
/// Назначение: schema definition для EF Core EnsureCreated/Migration.
/// В runtime-запросах (SELECT) этот класс НЕ используется — ADO.NET
/// возвращает данные напрямую в VerificationResult (record), минуя
/// ChangeTracker и materializtion cost EF Core.
/// 
/// РИСКИ:
/// - Id не является AutoIncrement — диктуется офисным сервером через Sync API.
///   Если офисный сервер случайно пришлёт Id=0 или отрицательный — SQLite
///   примет запись (INTEGER PRIMARY KEY допускает любые int значения).
///   Защита: валидация Id в SyncValidationService (1 ≤ Id ≤ 999999).
/// 
/// - SupersededById: самоссылочный FK. EF Core настраивает его как
///   необязательный (nullable) — отсутствие значения корректно для Actual.
///   Риск: круговая ссылка (A -> B -> A) при некорректных данных синхронизации.
///   Защита: проверка что SupersededById != Id в SyncValidationService.
/// 
/// УЯЗВИМОСТИ (CWE):
/// - CWE-20 (Improper Input Validation): данные приходят из внешнего Push API.
///   Все поля типа TEXT имеют MaxLength, принудительно применяемый EF Core.
///   Поля валидируются в SyncValidationService до записи.
/// </summary>
public sealed class PublicVersion
{
    /// <summary>
    /// 6-значный номер чертежа (000001–999999). INTEGER PRIMARY KEY.
    /// НЕ AutoIncrement: значение всегда поступает от офисного сервера.
    /// </summary>
    public int Id { get; set; }

    /// <summary>Шифр и наименование комплекта. TEXT(500) NOT NULL.</summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>Порядковый номер ревизии (1, 2, 3... → v01, v02). INTEGER NOT NULL.</summary>
    public int SequenceNumber { get; set; }

    /// <summary>Имя файла или папки выпуска. TEXT(500) NOT NULL.</summary>
    public string RawSourceName { get; set; } = string.Empty;

    /// <summary>true = альбом/папка файлов, false = одиночный PDF. BOOLEAN NOT NULL.</summary>
    public bool IsFolder { get; set; }

    /// <summary>
    /// Статус ревизии. INTEGER NOT NULL.
    /// 1 = Actual (В производстве работ)
    /// 2 = Obsolete (Аннулирован)
    /// 4 = Canceled (Отозван / удален из производства без авто-замены)
    /// </summary>
    public int Status { get; set; }

    /// <summary>Дата и время официального ввода в производство работ. DATETIME NOT NULL UTC.</summary>
    public DateTime PublishedAt { get; set; }

    /// <summary>Дата и время отзыва. NULL = ревизия актуальна. DATETIME NULL UTC.</summary>
    public DateTime? ObsoletedAt { get; set; }

    /// <summary>
    /// Id ревизии, которая заменила текущую. NULL = актуальная или нет замены.
    /// Самоссылочный FK: SupersededById → PublicVersions.Id.
    /// </summary>
    public int? SupersededById { get; set; }

    /// <summary>
    /// SHA-256 контрольная сумма (только для одиночных PDF, для папок = NULL).
    /// TEXT(64) NULL — 64 hex-символа строчными буквами.
    /// Позволяет пользователю убедиться, что у него физически тот же файл.
    /// </summary>
    public string? FileHashSha256 { get; set; }

    /// <summary>Точный размер готового документа в байтах. BIGINT NULL.</summary>
    public long? FileSizeBytes { get; set; }

    /// <summary>Примечание инженера о причине ревизии. TEXT(500) NULL.</summary>
    public string? Note { get; set; }

    /// <summary>Дата и время получения синхронизации от офисного сервера. DATETIME NOT NULL UTC.</summary>
    public DateTime SyncedAt { get; set; }
}
