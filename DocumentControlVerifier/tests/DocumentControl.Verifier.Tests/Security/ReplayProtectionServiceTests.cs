namespace DocumentControl.Verifier.Tests.Security;

using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Security;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// Unit-тесты для ReplayProtectionService.
///
/// ПАСПОРТ:
/// - Успешная валидация свежего запроса с уникальным Nonce.
/// - Блокировка повторного Nonce (защита от Replay Attack).
/// - Блокировка запросов с устаревшей временной меткой (> 300 секунд в прошлом).
/// - Блокировка запросов с временной меткой из будущего (> 300 секунд в будущем).
/// - Двухфазная валидация Nonce: CheckTimestampAndNonce не пишет в кэш; CommitNonce фиксирует.
/// - Валидация формата Nonce: 16..64 символов ASCII alnum, _, -.
/// </summary>
public sealed class ReplayProtectionServiceTests
{
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _config;

    public ReplayProtectionServiceTests()
    {
        _cache = new MemoryCache(new MemoryCacheOptions());
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Sync:TimestampToleranceSeconds"] = "300"
            })
            .Build();
    }

    [Fact]
    public void Validate_FreshTimestamp_UniqueNonce_ReturnsTrue()
    {
        // Arrange
        var service = new ReplayProtectionService(_cache, _config, NullLogger<ReplayProtectionService>.Instance);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Act (16-символьный валидный nonce)
        bool result = service.ValidateTimestampAndNonce(now, "nonce-valid-0001");

        // Assert
        Assert.True(result);
    }

    [Fact]
    public void Validate_DuplicateNonce_ReturnsFalse()
    {
        // Arrange
        var service = new ReplayProtectionService(_cache, _config, NullLogger<ReplayProtectionService>.Instance);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Первый вызов — успешен
        Assert.True(service.ValidateTimestampAndNonce(now, "nonce-replay-test"));

        // Второй вызов с тем же nonce — должен быть заблокирован
        bool replayResult = service.ValidateTimestampAndNonce(now, "nonce-replay-test");

        // Assert
        Assert.False(replayResult);
    }

    [Fact]
    public void Validate_TimestampTooOld_ReturnsFalse()
    {
        // Arrange
        var service = new ReplayProtectionService(_cache, _config, NullLogger<ReplayProtectionService>.Instance);
        long oldTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 301;

        // Act
        bool result = service.ValidateTimestampAndNonce(oldTimestamp, "nonce-valid-old1");

        // Assert
        Assert.False(result);
    }

    [Fact]
    public void Validate_TimestampTooFarInFuture_ReturnsFalse()
    {
        // Arrange
        var service = new ReplayProtectionService(_cache, _config, NullLogger<ReplayProtectionService>.Instance);
        long futureTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 305;

        // Act
        bool result = service.ValidateTimestampAndNonce(futureTimestamp, "nonce-valid-fut1");

        // Assert
        Assert.False(result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_InvalidNonce_ReturnsFalse(string? nonce)
    {
        // Arrange
        var service = new ReplayProtectionService(_cache, _config, NullLogger<ReplayProtectionService>.Instance);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Act
        bool result = service.ValidateTimestampAndNonce(now, nonce!);

        // Assert
        Assert.False(result);
    }

    // =========================================================================
    // Two-Phase Nonce Architecture Tests
    // =========================================================================

    [Fact]
    public void CheckTimestampAndNonce_ReadOnly_DoesNotMutateCache()
    {
        // Arrange
        var service = new ReplayProtectionService(_cache, _config, NullLogger<ReplayProtectionService>.Instance);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string testNonce = "nonce-preauth-01";

        // Act: Фаза 1 вызывается 3 раза подряд
        bool check1 = service.CheckTimestampAndNonce(now, testNonce);
        bool check2 = service.CheckTimestampAndNonce(now, testNonce);
        bool check3 = service.CheckTimestampAndNonce(now, testNonce);

        // Assert: Read-only вызов не мутирует кэш, все три вызова возвращают true
        Assert.True(check1);
        Assert.True(check2);
        Assert.True(check3);

        // Фаза 2: Фиксация в кэше
        bool commit1 = service.CommitNonce(testNonce);
        Assert.True(commit1);

        // Последующий вызов Фазы 1 теперь должен вернуть false (дубликат обнаружен)
        bool checkAfterCommit = service.CheckTimestampAndNonce(now, testNonce);
        Assert.False(checkAfterCommit);

        // Повторный Commit возвращает false
        bool commit2 = service.CommitNonce(testNonce);
        Assert.False(commit2);
    }

    // =========================================================================
    // Nonce Regex and Length Sanitization Tests
    // =========================================================================

    [Theory]
    [InlineData("short", false)]                                        // 5 символов (< 16)
    [InlineData("nonce-1", false)]                                      // 7 символов (< 16)
    [InlineData("123456789012345", false)]                              // 15 символов (< 16)
    [InlineData("1234567890123456", true)]                              // Ровно 16 символов (Min valid)
    [InlineData("aB3_kL9-xY2_zQ78", true)]                              // 16 символов (буквы, цифры, _, -)
    [InlineData("1234567890123456789012345678901234567890123456789012345678901234", true)]  // Ровно 64 символа (Max valid)
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345", false)] // 65 символов (> 64)
    [InlineData("nonce:with:colons", false)]                            // Содержит недопустимое ':'
    [InlineData("nonce with spaces", false)]                            // Содержит пробелы
    [InlineData("nonce$with@chars!", false)]                            // Спецсимволы
    public void NonceFormat_RegexSanitization_Enforced(string nonce, bool expectedValid)
    {
        // Arrange
        var service = new ReplayProtectionService(_cache, _config, NullLogger<ReplayProtectionService>.Instance);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Act
        bool result = service.CheckTimestampAndNonce(now, nonce);

        // Assert
        Assert.Equal(expectedValid, result);
    }

    // =========================================================================
    // L-3: Overflow-Safe Timestamp Check & L-2: Cache SizeLimit Tests
    // =========================================================================

    [Theory]
    [InlineData(long.MinValue)]
    [InlineData(-1L)]
    [InlineData(0L)]
    [InlineData(long.MaxValue)]
    public void CheckTimestampAndNonce_ExtremeTimestamps_DoNotOverflow_ReturnFalse(long extremeTimestamp)
    {
        var service = new ReplayProtectionService(_cache, _config, NullLogger<ReplayProtectionService>.Instance);

        bool result = service.CheckTimestampAndNonce(extremeTimestamp, "nonce-extreme-0001");

        Assert.False(result);
    }

    [Fact]
    public void CommitNonce_WithSizeLimitedMemoryCache_SetsEntrySizeAndEnforcesLimit()
    {
        using var sizedCache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = 2,
            CompactionPercentage = 0.5
        });
        var service = new ReplayProtectionService(sizedCache, _config, NullLogger<ReplayProtectionService>.Instance);

        Assert.True(service.CommitNonce("nonce-size-test-0001"));
        Assert.True(service.CommitNonce("nonce-size-test-0002"));
        Assert.Equal(2, sizedCache.Count);

        // Adding a 3rd entry with Size=1 under SizeLimit=2 must succeed without InvalidOperationException
        Assert.True(service.CommitNonce("nonce-size-test-0003"));
    }

    [Fact]
    public async Task CommitNonce_PersistsToUsedNonces_BlocksReplayAfterServiceRestart()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"replay_persist_{Guid.NewGuid():N}.db");
        try
        {
            string connStr = DatabaseInitializer.BuildConnectionString(dbPath);
            await DatabaseInitializer.InitializeAsync(connStr);

            var dbConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Path"] = dbPath,
                    ["Sync:TimestampToleranceSeconds"] = "300"
                })
                .Build();

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            const string nonce = "nonce-persist-restart-01";

            using (var cache1 = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 }))
            {
                var svc1 = new ReplayProtectionService(cache1, dbConfig, NullLogger<ReplayProtectionService>.Instance);
                Assert.True(svc1.ValidateTimestampAndNonce(now, nonce));
            }

            // Simulate process restart with fresh empty IMemoryCache
            using (var cache2 = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 }))
            {
                var svc2 = new ReplayProtectionService(cache2, dbConfig, NullLogger<ReplayProtectionService>.Instance);
                Assert.False(svc2.ValidateTimestampAndNonce(now, nonce));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            {
                if (File.Exists(f))
                {
                    try { File.Delete(f); } catch { }
                }
            }
        }
    }
}
