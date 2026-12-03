namespace DocumentControl.Application.DTOs;

/// <summary>
/// Тип действия для пакетной обработки.
/// </summary>
public enum BatchActionType
{
    RegisterPackage = 0,
    AddVersion = 1
}

/// <summary>
/// Статус предварительного просмотра одного элемента пакетной операции.
/// </summary>
public enum BatchItemPreviewStatus
{
    /// <summary>Операция будет выполнена успешно.</summary>
    WillSucceed = 0,

    /// <summary>Операция будет выполнена, но с предупреждением (например, повторная попытка).</summary>
    Warning = 1,

    /// <summary>Операция невыполнима и будет пропущена без прерывания остальных.</summary>
    WillFail = 2
}

/// <summary>
/// Один элемент пакетного запроса (путь + выбранное действие).
/// </summary>
public sealed record BatchRequestItem(string FullPath, BatchActionType Action);

/// <summary>
/// Результат предварительного просмотра одного элемента.
/// </summary>
public sealed record BatchPreviewItem(
    string FullPath,
    BatchActionType Action,
    BatchItemPreviewStatus Status,
    string Message,

    /// <summary>
    /// Ключ группировки — путь к родительскому комплекту (для версий) или сам путь (для комплектов).
    /// Используется для построения дерева в UI.
    /// </summary>
    string GroupKey
);

/// <summary>
/// Группа элементов предварительного просмотра, объединённых по родительскому комплекту.
/// </summary>
public sealed record BatchPreviewGroup(
    string GroupPath,
    string GroupLabel,
    IReadOnlyList<BatchPreviewItem> Items
);

/// <summary>
/// Итоговый результат предварительного просмотра пакетной операции.
/// </summary>
public sealed record BatchPreviewResult(
    IReadOnlyList<BatchPreviewGroup> Groups,
    int WillSucceedCount,
    int WarningCount,
    int WillFailCount
);

/// <summary>
/// Результат постановки пакетной операции в очередь воркера.
/// </summary>
public sealed record BatchQueueResult(
    int QueuedCount,
    int SkippedCount,
    IReadOnlyList<string> Messages
);
