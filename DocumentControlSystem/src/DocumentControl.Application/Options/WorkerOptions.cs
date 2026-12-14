namespace DocumentControl.Application.Options;

/// <summary>Worker configuration from appsettings.json → "Worker" section.</summary>
public sealed class WorkerOptions
{
    public const string SectionName = "Worker";

    /// <summary>How often to poll DB for pending tasks, in milliseconds.</summary>
    public int PollingIntervalMs { get; init; } = 1000;

    /// <summary>Hours after which error-state packages with no versions are auto-cleaned.</summary>
    public int ErrorTtlHours { get; init; } = 24;

    /// <summary>Optional custom path to the worker heartbeat file for cross-process health checks.</summary>
    public string? HeartbeatPath { get; init; }

    /// <summary>How often the worker updates its heartbeat file, in seconds.</summary>
    public int HeartbeatIntervalSeconds { get; init; } = 3;

    /// <summary>Максимально допустимый размер папки комплекта в МБ (по умолчанию 0 — без ограничений).</summary>
    public int MaxPackageSizeMb { get; init; } = 0;

    /// <summary>Максимально допустимый размер файла или папки версии в МБ (по умолчанию 100 МБ, 0 — без ограничений).</summary>
    public int MaxVersionSizeMb { get; init; } = 100;

    /// <summary>Количество дней хранения успешно отправленных записей SyncOutbox (Status = 1). По умолчанию 7 дней.</summary>
    public int OutboxSentRetentionDays { get; init; } = 7;

    /// <summary>Количество дней хранения проваленных записей SyncOutbox (Status = 2). По умолчанию 30 дней.</summary>
    public int OutboxFailedRetentionDays { get; init; } = 30;
}
