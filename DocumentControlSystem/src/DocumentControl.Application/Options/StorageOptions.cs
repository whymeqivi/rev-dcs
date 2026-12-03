namespace DocumentControl.Application.Options;

/// <summary>
/// Настройки постоянного хранилища документации (секция "Storage" в appsettings.json).
/// </summary>
public sealed class StorageOptions
{
    public const string SectionName = "Storage";

    /// <summary>
    /// Базовый корень папки Источник (рабочие черновики инженеров).
    /// Если не задан, используется FileMonitor:WatchPath.
    /// </summary>
    public string SourceRoot { get; set; } = string.Empty;

    /// <summary>
    /// Базовый корень папки Выход (готовая документация с QR-штампами).
    /// Может быть локальным каталогом или сетевым UNC-путём (\\SERVER\share).
    /// Если не задан, вывод выполняется локально в подпапку "_output" внутри каждого комплекта.
    /// </summary>
    public string OutputRoot { get; set; } = string.Empty;
}
