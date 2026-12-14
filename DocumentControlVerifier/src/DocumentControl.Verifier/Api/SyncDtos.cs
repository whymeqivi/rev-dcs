namespace DocumentControl.Verifier.Api;

/// <summary>
/// DTO элемента версии чертежа в запросе пакетной синхронизации.
/// </summary>
public sealed class SyncVersionItemDto
{
    /// <summary>6-значный номер чертежа (1..999999).</summary>
    public int Id { get; set; }

    /// <summary>Шифр и наименование комплекта (макс. 500 символов).</summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>Порядковый номер ревизии (1, 2, 3... -> v01, v02).</summary>
    public int SequenceNumber { get; set; }

    /// <summary>Имя файла или папки выпуска (макс. 500 символов).</summary>
    public string RawSourceName { get; set; } = string.Empty;

    /// <summary>Флаг: true = папка/альбом, false = одиночный PDF.</summary>
    public bool IsFolder { get; set; }

    /// <summary>
    /// Статус ревизии:
    /// 1 = Actual (В производстве работ),
    /// 2 = Obsolete (Аннулирован),
    /// 4 = Canceled (Отозван / удален из производства без авто-замены).
    /// </summary>
    public int Status { get; set; }

    /// <summary>Дата и время ввода в производство работ (UTC).</summary>
    public DateTime PublishedAt { get; set; }

    /// <summary>Дата и время отзыва (UTC, nullable).</summary>
    public DateTime? ObsoletedAt { get; set; }

    /// <summary>Номер ревизии, заменившей текущую (nullable, не может быть равен Id).</summary>
    public int? SupersededById { get; set; }

    /// <summary>SHA-256 контрольная сумма (64 hex-символа, только для одиночных PDF).</summary>
    public string? FileHashSha256 { get; set; }

    /// <summary>Размер файла в байтах (nullable, >= 0).</summary>
    public long? FileSizeBytes { get; set; }

    /// <summary>Примечание инженера (макс. 500 символов).</summary>
    public string? Note { get; set; }
}

/// <summary>
/// DTO запроса синхронизации. Поддерживает как объект со свойством Versions,
/// так и прямую десериализацию.
/// </summary>
public sealed class SyncRequestDto
{
    public List<SyncVersionItemDto>? Versions { get; set; }
    public bool ForceOverwrite { get; set; }
}

/// <summary>
/// DTO успешного ответа синхронизации.
/// </summary>
public sealed class SyncResponseDto
{
    public bool Success { get; set; } = true;
    public int ProcessedCount { get; set; }
    public int TotalRecords { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// DTO ответа проверки здоровья (Health Probe).
/// </summary>
public sealed class HealthResponseDto
{
    public string Status { get; set; } = "Healthy";
    public string Version { get; set; } = "1.0.0";
    public int RecordCount { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
}
