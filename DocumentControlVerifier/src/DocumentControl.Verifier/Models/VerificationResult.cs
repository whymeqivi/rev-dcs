namespace DocumentControl.Verifier.Models;

using System.Globalization;

/// <summary>
/// Статус ревизии чертежа в публичном реестре.
/// Числовые значения совпадают со значениями в БД (колонка Status INTEGER).
/// </summary>
public enum PublicVersionStatus
{
    /// <summary>Ревизия в производстве работ. Строительство разрешено.</summary>
    Actual = 1,

    /// <summary>Ревизия аннулирована более новой ревизией. Работы по этому чертежу запрещены.</summary>
    Obsolete = 2,

    /// <summary>Внутренняя ошибка сервера обработки - Error = 3. </summary>

    /// <summary>Ревизия отозвана / удалена из производства без авто-замены. Работы категорически запрещены.</summary>
    Canceled = 4
}

/// <summary>
/// Иммутабельная read-only модель результата верификации.
/// </summary>
public sealed record VerificationResult(
    int Id,
    string PackageName,
    int SequenceNumber,
    string RawSourceName,
    bool IsFolder,
    PublicVersionStatus Status,
    DateTime PublishedAt,
    DateTime? ObsoletedAt,
    int? SupersededById,
    string? FileHashSha256,
    long? FileSizeBytes,
    string? Note,
    DateTime SyncedAt
)
{
    /// <summary>Форматированный номер чертежа для отображения (например, "000045").</summary>
    public string FormattedId => Id.ToString("D6", CultureInfo.InvariantCulture);

    /// <summary>Форматированный номер ревизии (например, "v01", "v02").</summary>
    public string FormattedSequence => string.Format(CultureInfo.InvariantCulture, "v{0:D2}", SequenceNumber);

    /// <summary>Форматированный размер файла для отображения (например, "14.8 МБ").</summary>
    public string? FormattedFileSize => FileSizeBytes.HasValue
        ? string.Format(CultureInfo.InvariantCulture, "{0:F1} МБ ({1:N0} байт)", FileSizeBytes.Value / (1024.0 * 1024.0), FileSizeBytes.Value)
        : null;

    /// <summary>true если ревизия актуальна (В производстве работ).</summary>
    public bool IsActual => Status == PublicVersionStatus.Actual;

    /// <summary>true если ревизия аннулирована более новой версией.</summary>
    public bool IsObsolete => Status == PublicVersionStatus.Obsolete;

    /// <summary>true если ревизия отозвана / удалена из производства без авто-замены.</summary>
    public bool IsCanceled => Status == PublicVersionStatus.Canceled;
}
