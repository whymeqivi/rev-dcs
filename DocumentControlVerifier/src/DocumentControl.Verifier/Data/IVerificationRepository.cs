using DocumentControl.Verifier.Models;

namespace DocumentControl.Verifier.Data;

/// <summary>
/// Контракт репозитория верификации.
/// 
/// ПАСПОРТ ИНТЕРФЕЙСА:
/// Назначение: абстракция доступа к данным, обеспечивающая:
///   1. Тестируемость: в тестах подменяется InMemory-реализацией.
///   2. SRP: инфраструктурный код изолирован от бизнес-логики (Pages, API).
///   3. DIP (Dependency Inversion Principle): Pages зависят от абстракции,
///      не от конкретного ADO.NET кода.
/// 
/// РИСКИ:
/// - Если будущий разработчик добавит метод GetAll() — это создаст
///   вектор для массового дампа реестра без авторизации.
///   Регламент: интерфейс расширяется только по согласованию.
/// </summary>
public interface IVerificationRepository
{
    /// <summary>
    /// Возвращает публичные метаданные версии по 6-значному Id чертежа.
    /// Null если запись не найдена (неизвестный номер — не раскрываем детали).
    /// </summary>
    Task<VerificationResult?> GetByIdAsync(int id, CancellationToken ct = default);

    /// <summary>
    /// Вставляет новую запись или обновляет существующую (Upsert).
    /// Вызывается только из защищённого Sync API после проверки HMAC/Ed25519-подписи.
    /// </summary>
    Task UpsertAsync(PublicVersion version, CancellationToken ct = default);

    /// <summary>
    /// Пакетная вставка или обновление версий в одной транзакции (Batch Upsert).
    /// Используется для быстрой синхронизации и первичной инициализации реплики.
    /// </summary>
    Task<int> UpsertBatchAsync(IReadOnlyList<PublicVersion> versions, CancellationToken ct = default);

    /// <summary>
    /// Возвращает общее количество версий в публичном реестре.
    /// Используется для мониторинга работоспособности (Health Check).
    /// </summary>
    Task<int> GetCountAsync(CancellationToken ct = default);
}
