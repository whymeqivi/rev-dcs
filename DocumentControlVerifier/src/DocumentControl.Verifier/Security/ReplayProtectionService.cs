namespace DocumentControl.Verifier.Security;

using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Реализация защиты от Replay-атак на базе IMemoryCache.
///
/// ПАСПОРТ:
/// - Проверяет допустимость временной метки (Timestamp Skew <= ToleranceSeconds).
/// - Двухфазная валидация Nonce:
///   1. CheckTimestampAndNonce (Pre-Auth): read-only проверка дрейфа времени, формата Nonce
///      и отсутствия дубликата в кэше без записи в кэш. Предотвращает DoS и преждевременное сжигание Nonce.
///   2. CommitNonce (Post-Auth): фиксация Nonce в кэше строго ПОСЛЕ успешной верификации Ed25519.
/// - Строгая валидация формата Nonce через Regex: ^[a-zA-Z0-9_\-]{16,64}$
/// - Nonce кэшируется на срок (ToleranceSeconds * 2), что исключает возможность
///   повторного использования даже на границе временного окна.
/// </summary>
public sealed partial class ReplayProtectionService : IReplayProtectionService
{
    private const string NonceCachePrefix = "dcs_nonce:";
    private readonly IMemoryCache _cache;
    private readonly int _toleranceSeconds;
    private readonly ILogger<ReplayProtectionService> _logger;

    [GeneratedRegex("^[a-zA-Z0-9_\\-]{16,64}$")]
    private static partial Regex NonceRegex();

    public ReplayProtectionService(
        IMemoryCache cache,
        IConfiguration configuration,
        ILogger<ReplayProtectionService> logger)
    {
        _cache = cache;
        _logger = logger;
        _toleranceSeconds = configuration.GetValue<int>("Sync:TimestampToleranceSeconds",
            configuration.GetValue<int>("Sync:AllowedTimestampSkewSeconds", 300));
        if (_toleranceSeconds <= 0)
        {
            _toleranceSeconds = 300;
        }
    }

    /// <inheritdoc/>
    public bool CheckTimestampAndNonce(long timestampSeconds, string nonce)
    {
        if (string.IsNullOrWhiteSpace(nonce))
        {
            _logger.LogWarning("Replay protection: Nonce is missing or empty.");
            return false;
        }

        string trimmedNonce = nonce.Trim();
        if (!NonceRegex().IsMatch(trimmedNonce))
        {
            _logger.LogWarning("Replay protection: Nonce '{Nonce}' does not match required format (16..64 chars, ASCII alnum, _, -).", trimmedNonce);
            return false;
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        long diff = Math.Abs(now - timestampSeconds);

        if (diff > _toleranceSeconds)
        {
            _logger.LogWarning(
                "Replay protection: Timestamp skew violation. Request={Req}, Now={Now}, Diff={Diff}s, Tolerance={Tol}s",
                timestampSeconds, now, diff, _toleranceSeconds);
            return false;
        }

        string cacheKey = $"{NonceCachePrefix}{trimmedNonce}";

        // Read-only проверка наличия в кэше без мутации состояния
        lock (_cache)
        {
            if (_cache.TryGetValue(cacheKey, out _))
            {
                _logger.LogWarning("Replay protection: Duplicate nonce detected '{Nonce}'! Possible replay attack.", trimmedNonce);
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public bool CommitNonce(string nonce)
    {
        if (string.IsNullOrWhiteSpace(nonce))
            return false;

        string trimmedNonce = nonce.Trim();
        string cacheKey = $"{NonceCachePrefix}{trimmedNonce}";

        lock (_cache)
        {
            if (_cache.TryGetValue(cacheKey, out _))
            {
                _logger.LogWarning("Replay protection: Duplicate nonce commit detected '{Nonce}'! Race condition prevented.", trimmedNonce);
                return false;
            }

            var entryOptions = new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(_toleranceSeconds * 2)
            };
            _cache.Set(cacheKey, true, entryOptions);
        }

        _logger.LogDebug("Replay protection: Committed nonce '{Nonce}' to cache for {Ttl}s", trimmedNonce, _toleranceSeconds * 2);
        return true;
    }

    /// <inheritdoc/>
    public bool ValidateTimestampAndNonce(long timestampSeconds, string nonce)
    {
        if (!CheckTimestampAndNonce(timestampSeconds, nonce))
        {
            return false;
        }

        return CommitNonce(nonce);
    }
}
