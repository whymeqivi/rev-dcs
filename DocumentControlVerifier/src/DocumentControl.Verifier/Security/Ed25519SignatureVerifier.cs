using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace DocumentControl.Verifier.Security;

/// <summary>
/// Реализация верификатора Ed25519 на базе BouncyCastle.Cryptography (RFC 8032).
///
/// ПАСПОРТ КЛАССА:
/// - Чистый управляемый код (100% C#, zero native DLLs / zero unmanaged code).
/// - Длина открытого ключа: 32 байта (64 hex-символа / 44 base64-символа).
/// - Длина подписи: 64 байта (128 hex-символов / 88 base64-символов).
/// - Защита от сбоев: любые ошибки парсинга, поврежденные байты или неподходящие длины
///   безопасно возвращают false без выброса исключений наружу.
/// </summary>
public sealed class Ed25519SignatureVerifier : IEd25519SignatureVerifier
{
    private const int PublicKeyLength = 32;
    private const int SignatureLength = 64;

    private readonly byte[]? _defaultPublicKey;
    private readonly ILogger<Ed25519SignatureVerifier> _logger;

    public Ed25519SignatureVerifier(IConfiguration configuration, ILogger<Ed25519SignatureVerifier> logger)
    {
        _logger = logger;

        string? keyStr = configuration["Sync:DcsPublicKey"]
            ?? configuration["Sync:PublicKey"]
            ?? configuration["DCS_PUBLIC_KEY"]
            ?? configuration.GetSection("Sync:TrustedPublicKeys").GetChildren().FirstOrDefault()?.Value;
        if (!string.IsNullOrWhiteSpace(keyStr) && TryDecodeBytes(keyStr, PublicKeyLength, out byte[] keyBytes) && !IsAllZero(keyBytes))
        {
            _defaultPublicKey = keyBytes;
            _logger.LogInformation("Ed25519SignatureVerifier initialized with public key.");
        }
        else
        {
            _defaultPublicKey = null;
            _logger.LogWarning("Ed25519SignatureVerifier: Public key not configured, has invalid length, or is an all-zero key.");
        }
    }

    private static bool IsAllZero(byte[] bytes) => bytes.Length > 0 && bytes.All(b => b == 0);

    /// <inheritdoc/>
    public bool Verify(string rawPayload, string signature, string? publicKeyOverride = null)
    {
        if (string.IsNullOrEmpty(rawPayload) || string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        if (!TryDecodeBytes(signature, SignatureLength, out byte[] signatureBytes))
        {
            return false;
        }

        byte[]? pubKeyBytes = null;
        if (!string.IsNullOrWhiteSpace(publicKeyOverride))
        {
            if (!TryDecodeBytes(publicKeyOverride, PublicKeyLength, out pubKeyBytes) || IsAllZero(pubKeyBytes))
            {
                return false;
            }
        }
        else
        {
            pubKeyBytes = _defaultPublicKey;
        }

        if (pubKeyBytes is null || pubKeyBytes.Length != PublicKeyLength || IsAllZero(pubKeyBytes))
        {
            _logger.LogWarning("Ed25519 verification failed: no valid public key available.");
            return false;
        }

        byte[] dataBytes = Encoding.UTF8.GetBytes(rawPayload);
        return Verify(dataBytes, signatureBytes, pubKeyBytes);
    }

    /// <inheritdoc/>
    public bool Verify(byte[] dataBytes, byte[] signatureBytes, byte[]? publicKeyBytes = null)
    {
        if (dataBytes is null || signatureBytes is null)
            return false;

        if (signatureBytes.Length != SignatureLength)
            return false;

        byte[]? targetKey = publicKeyBytes ?? _defaultPublicKey;
        if (targetKey is null || targetKey.Length != PublicKeyLength || IsAllZero(targetKey))
            return false;

        try
        {
            var publicKeyParams = new Ed25519PublicKeyParameters(targetKey, 0);
            var verifier = new Ed25519Signer();
            verifier.Init(false, publicKeyParams);
            verifier.BlockUpdate(dataBytes, 0, dataBytes.Length);
            return verifier.VerifySignature(signatureBytes);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Ed25519 verification encountered parsing error.");
            return false;
        }
    }

    /// <summary>
    /// Безопасно декодирует строку из Hex или Base64 в массив байтов заданной длины.
    /// </summary>
    public static bool TryDecodeBytes(string input, int expectedLength, out byte[] result)
    {
        result = Array.Empty<byte>();
        if (string.IsNullOrWhiteSpace(input))
            return false;

        string trimmed = input.Trim();

        // 1. Попытка парсинга как Hex (длина строки = 2 * expectedLength)
        if (trimmed.Length == expectedLength * 2)
        {
            try
            {
                byte[] bytes = Convert.FromHexString(trimmed);
                if (bytes.Length == expectedLength)
                {
                    result = bytes;
                    return true;
                }
            }
            catch
            {
                // Fallback на Base64 ниже
            }
        }

        // 2. Попытка парсинга как Base64
        try
        {
            byte[] bytes = Convert.FromBase64String(trimmed);
            if (bytes.Length == expectedLength)
            {
                result = bytes;
                return true;
            }
        }
        catch
        {
            // Не является валидным Base64
        }

        return false;
    }
}
