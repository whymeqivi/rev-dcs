namespace DocumentControl.Application.Options;

/// <summary>
/// Настройки отдельного журнала действий пользователей (user_actions.log).
/// </summary>
public sealed class UserActionsLogOptions
{
    public const string SectionName = "UserActionsLog";

    /// <summary>Включен ли отдельный журнал действий пользователей (по умолчанию false).</summary>
    public bool IsEnabled { get; set; } = false;

    /// <summary>Логировать ли действия Администратора (по умолчанию true; если false, действия роли Administrator не пишутся).</summary>
    public bool LogAdminActions { get; set; } = true;

    /// <summary>Интервал ротации лог-файла: "Day", "Hour", "Month", "None" (по умолчанию "Day").</summary>
    public string RollingInterval { get; set; } = "Day";

    /// <summary>Количество сохраняемых архивных файлов ротации (по умолчанию 30).</summary>
    public int RetainedFileCountLimit { get; set; } = 30;

    /// <summary>Ограничение размера одного файла в МБ до ротации (по умолчанию 50 МБ, 0 — без ограничения).</summary>
    public int FileSizeLimitMb { get; set; } = 50;

    /// <summary>Имя основного файла журнала (по умолчанию "user_actions.log").</summary>
    public string FileName { get; set; } = "user_actions.log";

    /// <summary>Необязательный каталог журнала. Пусто — стандартная папка logs/ приложения.</summary>
    public string? LogDirectory { get; set; }
}
