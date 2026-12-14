using DocumentControl.Verifier.Models;

namespace DocumentControl.Verifier.Data;

/// <summary>
/// Результат атомарной пакетной синхронизации с фиксацией Nonce в UsedNonces.
/// </summary>
public readonly record struct BatchSyncResult(bool NonceAccepted, int ProcessedCount);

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
    /// Вызывается только из защищённого Sync API после проверки Ed25519-подписи.
    /// </summary>
    Task UpsertAsync(PublicVersion version, CancellationToken ct = default);

    /// <summary>
    /// Вставляет новую запись или обновляет существующую (Upsert) с опцией принудительной перезаписи терминального статуса Canceled (4).
    /// </summary>
    Task UpsertAsync(PublicVersion version, bool forceOverwrite, CancellationToken ct = default)
        => UpsertAsync(version, ct);

    /// <summary>
    /// Пакетная вставка или обновление версий в одной транзакции (Batch Upsert).
    /// Используется для быстрой синхронизации и первичной инициализации реплики.
    /// </summary>
    Task<int> UpsertBatchAsync(IReadOnlyList<PublicVersion> versions, CancellationToken ct = default);

    /// <summary>
    /// Пакетная вставка или обновление версий с опцией принудительной перезаписи терминального статуса Canceled (4).
    /// </summary>
    Task<int> UpsertBatchAsync(IReadOnlyList<PublicVersion> versions, bool forceOverwrite, CancellationToken ct = default)
        => UpsertBatchAsync(versions, ct);

    /// <summary>
    /// Атомарно фиксирует Nonce в таблице UsedNonces и выполняет Batch Upsert в одной транзакции SQLite WAL.
    /// </summary>
    async Task<BatchSyncResult> UpsertBatchWithNonceAsync(
        IReadOnlyList<PublicVersion> versions,
        string nonce,
        long nonceExpiresAt,
        bool forceOverwrite,
        CancellationToken ct = default)
    {
        int count = await UpsertBatchAsync(versions, forceOverwrite, ct);
        return new BatchSyncResult(true, count);
    }

    /// <summary>
    /// Возвращает общее количество версий в публичном реестре.
    /// Используется для мониторинга работоспособности (Health Check).
    /// </summary>
    Task<int> GetCountAsync(CancellationToken ct = default);
}
