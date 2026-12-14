namespace DocumentControl.Verifier.Security;

/// <summary>
/// Контракт сервиса защиты от атак повторного воспроизведения (Replay Protection).
///
/// ПАСПОРТ:
/// - Проверка временной метки (Timestamp Skew) в пределах допустимого окна (по умолчанию 300 секунд).
/// - Двухфазная валидация Nonce:
///   1. CheckTimestampAndNonce — read-only проверка до проверки криптографической подписи.
///   2. CommitNonce — атомарная фиксация Nonce в кэше строго ПОСЛЕ успешной проверки подписи Ed25519.
/// - Строгая валидация формата Nonce (regex ^[a-zA-Z0-9_\-]{16,64}$).
/// </summary>
public interface IReplayProtectionService
{
    /// <summary>
    /// Фаза 1 (Pre-Auth, read-only): Проверяет дрейф времени, формат Nonce и отсутствие Nonce в кэше.
    /// НЕ мутирует состояние кэша, предотвращая DoS и отравление кэша неавторизованными запросами.
    /// </summary>
    /// <param name="timestampSeconds">Unix-время запроса в секундах.</param>
    /// <param name="nonce">Строковый идентификатор запроса (16..64 символов ASCII alnum, _, -).</param>
    /// <returns>true если метка свежая, Nonce валиден и еще не использовался; иначе false.</returns>
    bool CheckTimestampAndNonce(long timestampSeconds, string nonce);

    /// <summary>
    /// Фаза 2 (Post-Auth, write): Сохраняет проверенный Nonce в кэш и персистентное хранилище (если настроено) на 2x срок окна толерантности.
    /// Вызывается СТРОГО после успешной верификации цифровой подписи Ed25519.
    /// </summary>
    /// <param name="nonce">Строковый идентификатор запроса.</param>
    /// <returns>true если Nonce успешно зафиксирован; false если Nonce уже был зафиксирован (защита от гонок).</returns>
    bool CommitNonce(string nonce);

    /// <summary>
    /// Резервирует Nonce в L1 IMemoryCache после успешной проверки подписи Ed25519
    /// (для последующей атомарной записи в UsedNonces внутри единой SQLite-транзакции).
    /// </summary>
    bool TryReserveNonceInMemory(string nonce) => CommitNonce(nonce);

    /// <summary>
    /// Возвращает Unix-время (UTC) истечения срока жизни Nonce (now + ToleranceSeconds * 2).
    /// </summary>
    long GetNonceExpirationUnixSeconds() => DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600;

    /// <summary>
    /// Атомарная проверка и сохранение Nonce (для обратной совместимости).
    /// </summary>
    bool ValidateTimestampAndNonce(long timestampSeconds, string nonce);
}
