namespace DocumentControl.Verifier.Security;

using System.Text.RegularExpressions;
using DocumentControl.Verifier.Data;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Реализация двухуровневой защиты от Replay-атак (L1 IMemoryCache + L2 SQLite UsedNonces).
///
/// ПАСПОРТ:
/// - Проверяет допустимость временной метки (Timestamp Skew <= ToleranceSeconds) без overflow при long.MinValue.
/// - Двухфазная валидация Nonce:
///   1. CheckTimestampAndNonce (Pre-Auth): read-only проверка дрейфа времени, формата Nonce
///      и отсутствия дубликата в L1-кэше без мутации кэша и без обращения к SQLite.
///   2. TryReserveNonceInMemory / CommitNonce (Post-Auth): фиксация Nonce строго ПОСЛЕ успешной верификации Ed25519.
///      Для /api/v1/sync-* запись в UsedNonces выполняется в одной транзакции SQLite WAL с UpsertBatch;
///      для одиночных вызовов CommitNonce выполняет атомарный INSERT INTO UsedNonces.
/// - Строгая валидация формата Nonce через Regex: ^[a-zA-Z0-9_\-]{16,64}$
/// - Nonce хранится на срок (ToleranceSeconds * 2), просроченные записи чистятся не чаще 1 раза в 60 секунд.
/// </summary>
public sealed partial class ReplayProtectionService : IReplayProtectionService
{
    private const string NonceCachePrefix = "dcs_nonce:";
    private static long _lastCleanupUnixSeconds;

    private readonly IMemoryCache _cache;
    private readonly int _toleranceSeconds;
    private readonly string? _connectionString;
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

        if (!string.IsNullOrWhiteSpace(configuration["Database:Path"]))
        {
            string dbPath = DatabaseInitializer.ResolveDbPath(configuration);
            _connectionString = DatabaseInitializer.BuildConnectionString(dbPath);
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

        if (timestampSeconds <= 0 || timestampSeconds < now - _toleranceSeconds || timestampSeconds > now + _toleranceSeconds)
        {
            _logger.LogWarning(
                "Replay protection: Timestamp skew violation. Request={Req}, Now={Now}, Tolerance={Tol}s",
                timestampSeconds, now, _toleranceSeconds);
            return false;
        }

        string cacheKey = $"{NonceCachePrefix}{trimmedNonce}";

        // Read-only проверка наличия в L1-кэше без мутации состояния
        lock (_cache)
        {
            if (_cache.TryGetValue(cacheKey, out _))
            {
                _logger.LogWarning("Replay protection: Duplicate nonce detected in L1 cache '{Nonce}'! Possible replay attack.", trimmedNonce);
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public bool TryReserveNonceInMemory(string nonce)
    {
        if (string.IsNullOrWhiteSpace(nonce))
            return false;

        string trimmedNonce = nonce.Trim();
        if (!NonceRegex().IsMatch(trimmedNonce))
            return false;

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
            }.SetSize(1);
            _cache.Set(cacheKey, true, entryOptions);
        }

        return true;
    }

    /// <inheritdoc/>
    public long GetNonceExpirationUnixSeconds()
        => DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (_toleranceSeconds * 2L);

    /// <inheritdoc/>
    public bool CommitNonce(string nonce)
    {
        if (!TryReserveNonceInMemory(nonce))
            return false;

        string trimmedNonce = nonce.Trim();

        if (!string.IsNullOrEmpty(_connectionString))
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long expiresAt = now + (_toleranceSeconds * 2L);

            try
            {
                using var connection = DatabaseInitializer.OpenConfiguredSqliteConnectionAsync(_connectionString).GetAwaiter().GetResult();
                using var transaction = connection.BeginTransaction();

                using (var insertCmd = connection.CreateCommand())
                {
                    insertCmd.Transaction = transaction;
                    insertCmd.CommandText = "INSERT INTO UsedNonces (Nonce, ExpiresAt) VALUES (@Nonce, @ExpiresAt);";
                    insertCmd.Parameters.Add(new SqliteParameter("@Nonce", SqliteType.Text) { Value = trimmedNonce });
                    insertCmd.Parameters.Add(new SqliteParameter("@ExpiresAt", SqliteType.Integer) { Value = expiresAt });
                    insertCmd.ExecuteNonQuery();
                }

                TryCleanupExpiredNoncesSync(connection, transaction, now);
                transaction.Commit();
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                _logger.LogWarning("Replay protection: Nonce '{Nonce}' already exists in SQLite UsedNonces! Replay prevented.", trimmedNonce);
                return false;
            }
        }

        _logger.LogDebug("Replay protection: Committed nonce '{Nonce}' for {Ttl}s", trimmedNonce, _toleranceSeconds * 2);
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

    internal static async Task TryCleanupExpiredNoncesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long nowUnixSeconds,
        CancellationToken ct)
    {
        long last = Interlocked.Read(ref _lastCleanupUnixSeconds);
        if (nowUnixSeconds - last < 60)
            return;

        if (Interlocked.CompareExchange(ref _lastCleanupUnixSeconds, nowUnixSeconds, last) != last)
            return;

        await using var cleanupCmd = connection.CreateCommand();
        cleanupCmd.Transaction = transaction;
        cleanupCmd.CommandText = "DELETE FROM UsedNonces WHERE ExpiresAt < @Now;";
        cleanupCmd.Parameters.Add(new SqliteParameter("@Now", SqliteType.Integer) { Value = nowUnixSeconds });
        await cleanupCmd.ExecuteNonQueryAsync(ct);
    }

    private static void TryCleanupExpiredNoncesSync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long nowUnixSeconds)
    {
        long last = Interlocked.Read(ref _lastCleanupUnixSeconds);
        if (nowUnixSeconds - last < 60)
            return;

        if (Interlocked.CompareExchange(ref _lastCleanupUnixSeconds, nowUnixSeconds, last) != last)
            return;

        using var cleanupCmd = connection.CreateCommand();
        cleanupCmd.Transaction = transaction;
        cleanupCmd.CommandText = "DELETE FROM UsedNonces WHERE ExpiresAt < @Now;";
        cleanupCmd.Parameters.Add(new SqliteParameter("@Now", SqliteType.Integer) { Value = nowUnixSeconds });
        cleanupCmd.ExecuteNonQuery();
    }
}
