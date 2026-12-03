namespace DocumentControl.Application.Interfaces;

using DocumentControl.Application.DTOs;

/// <summary>
/// Сервис пакетной регистрации комплектов и версий.
/// Поддерживает предварительный просмотр (preview) без реального выполнения,
/// а затем атомарную постановку подтверждённых операций в очередь воркера.
/// </summary>
public interface IBatchRegistrationService
{
    /// <summary>
    /// Возвращает предварительный просмотр результатов пакетной операции без реального выполнения.
    /// Каждый элемент получает статус: WillSucceed, Warning или WillFail.
    /// </summary>
    Task<BatchPreviewResult> PreviewAsync(
        IReadOnlyList<BatchRequestItem> items,
        CancellationToken ct = default);

    /// <summary>
    /// Ставит элементы пакетной операции в очередь воркера.
    /// Элементы, которые не могут быть выполнены, пропускаются без прерывания остальных.
    /// </summary>
    Task<BatchQueueResult> QueueAsync(
        IReadOnlyList<BatchRequestItem> items,
        CancellationToken ct = default);
}
