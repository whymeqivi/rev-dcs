using DocumentControl.Verifier.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;

namespace DocumentControl.Verifier.Data;

/// <summary>
/// ADO.NET реализация репозитория верификации.
/// 
/// ПАСПОРТ КЛАССА:
/// Назначение: runtime-доступ к PublicVersions через прямые параметризованные
/// SQL-запросы (ADO.NET), минуя ChangeTracker и overhead EF Core.
/// 
/// Почему ADO.NET вместо EF Core для чтения:
/// - SELECT по INTEGER PK — самый простой возможный запрос.
/// - EF Core добавляет ~0.1–0.5 мс на LINQ→SQL трансляцию + ChangeTracker.
/// - ADO.NET SqliteDataReader: data→object mapping без reflection overhead.
/// - При 1000 req/s разница составляет 100–500 мс дополнительного CPU time/сек.
/// 
/// Cache-Aside Pattern (IMemoryCache):
/// - GetByIdAsync сначала проверяет кэш.
/// - При cache miss — один SELECT к SQLite, результат кэшируется на CacheTtl.
/// - При Upsert (синхронизация) — кэш для данного Id инвалидируется немедленно.
/// 
/// РИСКИ:
/// 1. Cache Poisoning: если злоумышленник найдёт способ подменить данные
///    в кэше напрямую (например, через reflection). 
///    Защита: IMemoryCache изолирован в DI, ключи — строго типизированные int Id.
/// 
/// 2. TOCTOU (Time-of-Check-Time-of-Use): между моментом чтения из кэша
///    и моментом отображения ревизия может быть отозвана.
///    Оценка риска: TTL = 60 секунд. В худшем случае прораб видит статус
///    "АКТУАЛЕН" ещё 60 сек после отзыва. Это приемлемо для строительства
///    (аннулирование занимает часы), но не для атомной или авиационной отрасли.
///    При необходимости TTL можно снизить до 10 сек.
/// 
/// 3. SQL Injection (CWE-89): Все параметры передаются через SqliteParameter
///    с типизацией SqliteType.Integer. Строковый интерполяцией в SQL нет нигде.
///    Это гарантирует абсолютную защиту от SQLi.
/// 
/// 4. Connection Pool Exhaustion: SqliteConnection создаётся per-request через
///    IDbConnectionFactory (Singleton). Пул соединений SQLite настроен через
///    connection string (Pooling=True; Cache=Shared).
/// 
/// УЯЗВИМОСТИ (CWE):
/// - CWE-404 (Improper Resource Shutdown): using-блоки гарантируют закрытие
///   SqliteConnection и SqliteCommand даже при исключениях.
/// </summary>
public sealed class VerificationRepository : IVerificationRepository
{
    // Ключ кэша: "pv:{id}" — префикс "pv:" (PublicVersion) изолирует ключи
    // от других возможных записей в IMemoryCache приложения.
    private const string CacheKeyPrefix = "pv:";

    // TTL кэша: 60 секунд. Баланс между свежестью данных и нагрузкой на SQLite.
    // Можно вынести в конфигурацию при необходимости тонкой настройки.
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    // Семафор для сериализации операций записи.
    // SQLite в режиме WAL поддерживает параллельное чтение, но строго одного писателя.
    // SemaphoreSlim(1, 1) исключает блокировки и SQLiteBusyException при конкурентных пакетах синхронизации.
    private static readonly SemaphoreSlim WriteSemaphore = new(1, 1);

    private readonly string _connectionString;
    private readonly IMemoryCache _cache;
    private readonly ILogger<VerificationRepository> _logger;

    public VerificationRepository(
        IConfiguration configuration,
        IMemoryCache cache,
        ILogger<VerificationRepository> logger)
    {
        // Connection string строится здесь, а не инжектируется строкой,
        // чтобы контролировать параметры безопасности:
        // - Mode=ReadWriteCreate: создаёт файл при первом запуске
        // - Cache=Shared: разделяемый кэш страниц между соединениями (для WAL)
        // - Pooling=True: пул соединений (не пересоздаём соединение на каждый запрос)
        string dbPath = DatabaseInitializer.ResolveDbPath(configuration);
        _connectionString = DatabaseInitializer.BuildConnectionString(dbPath);

        _cache = cache;
        _logger = logger;
    }

    /// <inheritdoc/>
    public async Task<VerificationResult?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        // Попытка получить из кэша (Cache-Aside)
        string cacheKey = $"{CacheKeyPrefix}{id}";
        if (_cache.TryGetValue(cacheKey, out VerificationResult? cached))
        {
            _logger.LogDebug("Cache hit for version Id={Id}", id);
            return cached;
        }

        // Cache miss — запрос к SQLite
        _logger.LogDebug("Cache miss for version Id={Id}, querying SQLite", id);

        await using var connection = await DatabaseInitializer.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        // Единственный SELECT в системе. Параметризованный, без string interpolation.
        // INTEGER PRIMARY KEY в SQLite — это псевдоним RowId, поиск O(log N) по B-Tree.
        const string sql = """
            SELECT Id, PackageName, SequenceNumber, RawSourceName, IsFolder,
                   Status, PublishedAt, ObsoletedAt, SupersededById,
                   FileHashSha256, FileSizeBytes, Note, SyncedAt
            FROM PublicVersions
            WHERE Id = @Id
            LIMIT 1
            """;

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        // Строгая типизация параметра: SqliteType.Integer исключает любой
        // вариант SQL Injection через числовой параметр.
        command.Parameters.Add(new SqliteParameter("@Id", SqliteType.Integer) { Value = id });

        await using var reader = await command.ExecuteReaderAsync(ct);

        if (!await reader.ReadAsync(ct))
        {
            // Не найдено — кэшируем null на короткое время,
            // чтобы боты-скраперы не могли создать нагрузку на SQLite
            // перебором несуществующих номеров (Cache negative result).
            _cache.Set(
                cacheKey,
                (VerificationResult?)null,
                new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(10)
                }.SetSize(1));
            return null;
        }

        var result = MapRow(reader);

        // Кэшируем найденный результат на полный TTL
        _cache.Set(
            cacheKey,
            result,
            new MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = CacheTtl
            }.SetSize(1));
        return result;
    }

    /// <inheritdoc/>
    public Task UpsertAsync(PublicVersion version, CancellationToken ct = default)
        => UpsertAsync(version, forceOverwrite: false, ct);

    /// <inheritdoc/>
    public async Task UpsertAsync(PublicVersion version, bool forceOverwrite, CancellationToken ct = default)
    {
        await WriteSemaphore.WaitAsync(ct);
        try
        {
            await using var connection = await DatabaseInitializer.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

            // INSERT ... ON CONFLICT(Id) DO UPDATE — атомарный upsert SQLite без внутреннего DELETE,
            // чтобы не срабатывал триггер FOREIGN KEY ON DELETE SET NULL на поле SupersededById других версий.
            // Монотонность терминального статуса: Canceled (4) не откатывается назад без @ForceOverwrite = 1.
            const string sql = """
                INSERT INTO PublicVersions
                    (Id, PackageName, SequenceNumber, RawSourceName, IsFolder,
                     Status, PublishedAt, ObsoletedAt, SupersededById,
                     FileHashSha256, FileSizeBytes, Note, SyncedAt)
                VALUES
                    (@Id, @PackageName, @SequenceNumber, @RawSourceName, @IsFolder,
                     @Status, @PublishedAt, @ObsoletedAt, @SupersededById,
                     @FileHashSha256, @FileSizeBytes, @Note, @SyncedAt)
                ON CONFLICT(Id) DO UPDATE SET
                    PackageName = excluded.PackageName,
                    SequenceNumber = excluded.SequenceNumber,
                    RawSourceName = excluded.RawSourceName,
                    IsFolder = excluded.IsFolder,
                    Status = excluded.Status,
                    PublishedAt = excluded.PublishedAt,
                    ObsoletedAt = excluded.ObsoletedAt,
                    SupersededById = excluded.SupersededById,
                    FileHashSha256 = excluded.FileHashSha256,
                    FileSizeBytes = excluded.FileSizeBytes,
                    Note = excluded.Note,
                    SyncedAt = excluded.SyncedAt
                WHERE PublicVersions.Status != 4 OR @ForceOverwrite = 1
                """;

            await using var command = connection.CreateCommand();
            command.CommandText = sql;

            // Все параметры строго типизированы. Text-поля ограничены MaxLength
            // ещё на уровне SyncValidationService до вызова этого метода.
            command.Parameters.Add(new SqliteParameter("@Id", SqliteType.Integer) { Value = version.Id });
            command.Parameters.Add(new SqliteParameter("@PackageName", SqliteType.Text) { Value = version.PackageName });
            command.Parameters.Add(new SqliteParameter("@SequenceNumber", SqliteType.Integer) { Value = version.SequenceNumber });
            command.Parameters.Add(new SqliteParameter("@RawSourceName", SqliteType.Text) { Value = version.RawSourceName });
            command.Parameters.Add(new SqliteParameter("@IsFolder", SqliteType.Integer) { Value = version.IsFolder ? 1 : 0 });
            command.Parameters.Add(new SqliteParameter("@Status", SqliteType.Integer) { Value = version.Status });
            command.Parameters.Add(new SqliteParameter("@PublishedAt", SqliteType.Text) { Value = version.PublishedAt.ToUniversalTime().ToString("O") });
            command.Parameters.Add(new SqliteParameter("@ObsoletedAt", SqliteType.Text) { Value = version.ObsoletedAt.HasValue ? version.ObsoletedAt.Value.ToUniversalTime().ToString("O") : DBNull.Value });
            command.Parameters.Add(new SqliteParameter("@SupersededById", SqliteType.Integer) { Value = (object?)version.SupersededById ?? DBNull.Value });
            command.Parameters.Add(new SqliteParameter("@FileHashSha256", SqliteType.Text) { Value = (object?)version.FileHashSha256 ?? DBNull.Value });
            command.Parameters.Add(new SqliteParameter("@FileSizeBytes", SqliteType.Integer) { Value = (object?)version.FileSizeBytes ?? DBNull.Value });
            command.Parameters.Add(new SqliteParameter("@Note", SqliteType.Text) { Value = (object?)version.Note ?? DBNull.Value });
            command.Parameters.Add(new SqliteParameter("@SyncedAt", SqliteType.Text) { Value = DateTime.UtcNow.ToString("O") });
            command.Parameters.Add(new SqliteParameter("@ForceOverwrite", SqliteType.Integer) { Value = forceOverwrite ? 1 : 0 });

            await command.ExecuteNonQueryAsync(ct);

            // Инвалидация кэша: немедленно удаляем устаревшую запись.
            // Следующий запрос к /v/{id} гарантированно получит свежие данные из SQLite.
            string cacheKey = $"{CacheKeyPrefix}{version.Id}";
            _cache.Remove(cacheKey);

            _logger.LogInformation("Upserted PublicVersion Id={Id} Status={Status} ForceOverwrite={Force}", version.Id, version.Status, forceOverwrite);
        }
        finally
        {
            WriteSemaphore.Release();
        }
    }

    /// <inheritdoc/>
    public Task<int> UpsertBatchAsync(IReadOnlyList<PublicVersion> versions, CancellationToken ct = default)
        => UpsertBatchAsync(versions, forceOverwrite: false, ct);

    /// <inheritdoc/>
    public async Task<int> UpsertBatchAsync(IReadOnlyList<PublicVersion> versions, bool forceOverwrite, CancellationToken ct = default)
    {
        if (versions.Count == 0)
            return 0;

        await WriteSemaphore.WaitAsync(ct);
        try
        {
            await using var connection = await DatabaseInitializer.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

            await ExecuteUpsertBatchAsync(connection, transaction, versions, forceOverwrite, ct);
            await transaction.CommitAsync(ct);

            InvalidateCacheForVersions(versions);
            _logger.LogInformation("Batch upsert completed for {Count} versions (ForceOverwrite={Force})", versions.Count, forceOverwrite);
            return versions.Count;
        }
        finally
        {
            WriteSemaphore.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<BatchSyncResult> UpsertBatchWithNonceAsync(
        IReadOnlyList<PublicVersion> versions,
        string nonce,
        long nonceExpiresAt,
        bool forceOverwrite,
        CancellationToken ct = default)
    {
        if (versions.Count == 0)
            return new BatchSyncResult(true, 0);

        await WriteSemaphore.WaitAsync(ct);
        try
        {
            await using var connection = await DatabaseInitializer.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

            try
            {
                await using var nonceCmd = connection.CreateCommand();
                nonceCmd.Transaction = transaction;
                nonceCmd.CommandText = "INSERT INTO UsedNonces (Nonce, ExpiresAt) VALUES (@Nonce, @ExpiresAt);";
                nonceCmd.Parameters.Add(new SqliteParameter("@Nonce", SqliteType.Text) { Value = nonce.Trim() });
                nonceCmd.Parameters.Add(new SqliteParameter("@ExpiresAt", SqliteType.Integer) { Value = nonceExpiresAt });
                await nonceCmd.ExecuteNonQueryAsync(ct);
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                await transaction.RollbackAsync(CancellationToken.None);
                _logger.LogWarning("Replay protection: SQLite UsedNonces rejected duplicate nonce '{Nonce}'.", nonce);
                return new BatchSyncResult(false, 0);
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await DocumentControl.Verifier.Security.ReplayProtectionService.TryCleanupExpiredNoncesAsync(
                connection,
                transaction,
                now,
                ct);

            await ExecuteUpsertBatchAsync(connection, transaction, versions, forceOverwrite, ct);
            await transaction.CommitAsync(ct);

            InvalidateCacheForVersions(versions);
            _logger.LogInformation(
                "Batch upsert with UsedNonces completed for {Count} versions (ForceOverwrite={Force})",
                versions.Count, forceOverwrite);

            return new BatchSyncResult(true, versions.Count);
        }
        finally
        {
            WriteSemaphore.Release();
        }
    }

    private static async Task ExecuteUpsertBatchAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        IReadOnlyList<PublicVersion> versions,
        bool forceOverwrite,
        CancellationToken ct)
    {
        const string sql = """
            INSERT INTO PublicVersions
                (Id, PackageName, SequenceNumber, RawSourceName, IsFolder,
                 Status, PublishedAt, ObsoletedAt, SupersededById,
                 FileHashSha256, FileSizeBytes, Note, SyncedAt)
            VALUES
                (@Id, @PackageName, @SequenceNumber, @RawSourceName, @IsFolder,
                 @Status, @PublishedAt, @ObsoletedAt, @SupersededById,
                 @FileHashSha256, @FileSizeBytes, @Note, @SyncedAt)
            ON CONFLICT(Id) DO UPDATE SET
                PackageName = excluded.PackageName,
                SequenceNumber = excluded.SequenceNumber,
                RawSourceName = excluded.RawSourceName,
                IsFolder = excluded.IsFolder,
                Status = excluded.Status,
                PublishedAt = excluded.PublishedAt,
                ObsoletedAt = excluded.ObsoletedAt,
                SupersededById = excluded.SupersededById,
                FileHashSha256 = excluded.FileHashSha256,
                FileSizeBytes = excluded.FileSizeBytes,
                Note = excluded.Note,
                SyncedAt = excluded.SyncedAt
            WHERE PublicVersions.Status != 4 OR @ForceOverwrite = 1
            """;

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;

        var pId = command.Parameters.Add("@Id", SqliteType.Integer);
        var pPackage = command.Parameters.Add("@PackageName", SqliteType.Text);
        var pSeq = command.Parameters.Add("@SequenceNumber", SqliteType.Integer);
        var pRaw = command.Parameters.Add("@RawSourceName", SqliteType.Text);
        var pFolder = command.Parameters.Add("@IsFolder", SqliteType.Integer);
        var pStatus = command.Parameters.Add("@Status", SqliteType.Integer);
        var pPub = command.Parameters.Add("@PublishedAt", SqliteType.Text);
        var pObs = command.Parameters.Add("@ObsoletedAt", SqliteType.Text);
        var pSup = command.Parameters.Add("@SupersededById", SqliteType.Integer);
        var pHash = command.Parameters.Add("@FileHashSha256", SqliteType.Text);
        var pSize = command.Parameters.Add("@FileSizeBytes", SqliteType.Integer);
        var pNote = command.Parameters.Add("@Note", SqliteType.Text);
        var pSync = command.Parameters.Add("@SyncedAt", SqliteType.Text);
        var pForce = command.Parameters.Add("@ForceOverwrite", SqliteType.Integer);
        pForce.Value = forceOverwrite ? 1 : 0;

        string syncedAtNow = DateTime.UtcNow.ToString("O");

        // Вставляем сначала актуальные/конечные версии (без SupersededById) и от новых к старым,
        // чтобы при включенных внешних ключах целевая запись SupersededById уже существовала в таблице.
        var orderedVersions = versions
            .OrderBy(v => v.SupersededById.HasValue ? 1 : 0)
            .ThenByDescending(v => v.SequenceNumber)
            .ThenByDescending(v => v.Id);

        foreach (var version in orderedVersions)
        {
            pId.Value = version.Id;
            pPackage.Value = version.PackageName;
            pSeq.Value = version.SequenceNumber;
            pRaw.Value = version.RawSourceName;
            pFolder.Value = version.IsFolder ? 1 : 0;
            pStatus.Value = version.Status;
            pPub.Value = version.PublishedAt.ToUniversalTime().ToString("O");
            pObs.Value = version.ObsoletedAt.HasValue ? version.ObsoletedAt.Value.ToUniversalTime().ToString("O") : DBNull.Value;
            pSup.Value = (object?)version.SupersededById ?? DBNull.Value;
            pHash.Value = (object?)version.FileHashSha256 ?? DBNull.Value;
            pSize.Value = (object?)version.FileSizeBytes ?? DBNull.Value;
            pNote.Value = (object?)version.Note ?? DBNull.Value;
            pSync.Value = syncedAtNow;

            await command.ExecuteNonQueryAsync(ct);
        }
    }

    private void InvalidateCacheForVersions(IReadOnlyList<PublicVersion> versions)
    {
        foreach (var version in versions)
        {
            _cache.Remove($"{CacheKeyPrefix}{version.Id}");
        }
    }

    /// <inheritdoc/>
    public async Task<int> GetCountAsync(CancellationToken ct = default)
    {
        await using var connection = await DatabaseInitializer.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(1) FROM PublicVersions";

        object? result = await command.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Маппинг строки SqliteDataReader → VerificationResult.
    /// Выполняется вручную (без reflection/AutoMapper) — максимальная производительность.
    /// Порядок колонок фиксирован и совпадает с SELECT выше.
    /// </summary>
    private static VerificationResult MapRow(SqliteDataReader r)
    {
        return new VerificationResult(
            Id: r.GetInt32(0),
            PackageName: r.GetString(1),
            SequenceNumber: r.GetInt32(2),
            RawSourceName: r.GetString(3),
            IsFolder: r.GetInt32(4) != 0,
            Status: (PublicVersionStatus)r.GetInt32(5),
            PublishedAt: DateTime.Parse(r.GetString(6), null, System.Globalization.DateTimeStyles.RoundtripKind),
            ObsoletedAt: r.IsDBNull(7) ? null : DateTime.Parse(r.GetString(7), null, System.Globalization.DateTimeStyles.RoundtripKind),
            SupersededById: r.IsDBNull(8) ? null : r.GetInt32(8),
            FileHashSha256: r.IsDBNull(9) ? null : r.GetString(9),
            FileSizeBytes: r.IsDBNull(10) ? null : r.GetInt64(10),
            Note: r.IsDBNull(11) ? null : r.GetString(11),
            SyncedAt: DateTime.Parse(r.GetString(12), null, System.Globalization.DateTimeStyles.RoundtripKind)
        );
    }
}
