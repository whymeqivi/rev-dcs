namespace DocumentControl.Application.Interfaces;

/// <summary>
/// Сервис управления и мониторинга папки Выхода (готовой документации).
/// Отвечает за вычисление путей зеркалирования структуры Источника в Выход
/// и отслеживание доступности сетевого хранилища Выхода.
/// </summary>
public interface IOutputStorageService : IDisposable
{
    /// <summary>Базовый путь к корню папки Выход.</summary>
    string OutputRoot { get; }

    /// <summary>Базовый путь к корню папки Источник.</summary>
    string SourceRoot { get; }

    /// <summary>Задан ли отдельный путь к папке Выхода.</summary>
    bool IsConfigured { get; }

    /// <summary>Текущий статус подключения к папке Выхода.</summary>
    StorageConnectionStatus ConnectionStatus { get; }

    /// <summary>Последнее сообщение об ошибке подключения к хранилищу.</summary>
    string? LastErrorMessage { get; }

    /// <summary>Событие изменения статуса связи с хранилищем Выхода.</summary>
    event EventHandler<StorageStatusChangedEventArgs>? StatusChanged;

    /// <summary>
    /// Запускает немедленную проверку доступности хранилища Выхода.
    /// </summary>
    void TriggerConnectivityProbe();

    /// <summary>
    /// Разрешает путь к целевой папке ревизии в Выходе, проецируя структуру каталогов Источника.
    /// Если отдельная папка Выхода не задана, возвращает локальный путь в "_output" внутри комплекта.
    /// </summary>
    string ResolveOutputVersionFolder(string packageFolderPath, string packageName, string versionOutputFolderName);
}
