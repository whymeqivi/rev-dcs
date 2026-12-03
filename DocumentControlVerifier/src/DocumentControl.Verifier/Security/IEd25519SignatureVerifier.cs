namespace DocumentControl.Verifier.Security;

/// <summary>
/// Контракт верификатора криптографической подписи Ed25519 (RFC 8032).
///
/// ПАСПОРТ:
/// Назначение: Проверка подлинности и целостности входящих sync-запросов от DCS Master.
/// Реализация: Чистый управляемый BouncyCastle.Cryptography без нативных зависимостей.
/// Приватный ключ хранится строго на DCS Master. Верификатор оперирует исключительно
/// публичным ключом (32 байта).
/// </summary>
public interface IEd25519SignatureVerifier
{
    /// <summary>
    /// Проверяет подпись Ed25519 для канонической строки полезной нагрузки ("{timestamp}:{nonce}:{body}").
    /// </summary>
    /// <param name="rawPayload">Сырая каноническая строка полезной нагрузки (UTF-8).</param>
    /// <param name="signature">Подпись в формате Hex (128 символов) или Base64 (88 символов).</param>
    /// <param name="publicKeyOverride">Опциональный публичный ключ для тестирования или ротации ключей.</param>
    /// <returns>true если подпись валидна; false при любом несоответствии, ошибке формата или подделки.</returns>
    bool Verify(string rawPayload, string signature, string? publicKeyOverride = null);

    /// <summary>
    /// Проверяет подпись Ed25519 для массива байтов.
    /// </summary>
    bool Verify(byte[] dataBytes, byte[] signatureBytes, byte[]? publicKeyBytes = null);
}
