using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using DocumentControl.Application.Common;
using DocumentControl.Application.Sync;
using DocumentControl.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocumentControl.Infrastructure.Sync;

/// <summary>
/// SQLite-backed sync outbox service. Uses raw ADO.NET (no EF Core) with shared PRAGMA helper
/// and supports participating in an active EF Core/SQLite transaction.
/// </summary>
public sealed class SyncOutboxService : ISyncOutboxService
{
    private const int CleanupBatchSize = 1000;

    private readonly string _connectionString;
    private readonly ILogger<SyncOutboxService> _logger;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public SyncOutboxService(IConfiguration configuration, ILogger<SyncOutboxService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        string dbPath = AppPathResolver.ResolveDatabasePath(configuration["Database:Path"]);
        _connectionString = SqliteConnectionHelper.BuildConnectionString(dbPath);
    }

    /// <inheritdoc/>
    public async Task EnsureTableAsync(CancellationToken ct = default)
    {
        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        const string ddl = """
            CREATE TABLE IF NOT EXISTS SyncOutbox (
                Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                NodeId        TEXT    NOT NULL,
                PayloadJson   TEXT    NOT NULL,
                Status        INTEGER NOT NULL DEFAULT 0,
                AttemptCount  INTEGER NOT NULL DEFAULT 0,
                CreatedAt     TEXT    NOT NULL,
                LastAttemptAt TEXT,
                LastError     TEXT,
                NextRetryAt   TEXT
            );
            """;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = ddl;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Идемпотентная миграция существующих БД под BEGIN IMMEDIATE (защита от межпроцессной гонки Web + Worker)
        await using (var beginCmd = conn.CreateCommand())
        {
            beginCmd.CommandText = "BEGIN IMMEDIATE;";
            await beginCmd.ExecuteNonQueryAsync(ct);
        }

        try
        {
            var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var pragmaCmd = conn.CreateCommand())
            {
                pragmaCmd.CommandText = "PRAGMA table_info(SyncOutbox);";
                await using var reader = await pragmaCmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    existingColumns.Add(reader.GetString(1));
                }
            }

            if (!existingColumns.Contains("NextRetryAt"))
            {
                try
                {
                    await using var alterCmd = conn.CreateCommand();
                    alterCmd.CommandText = "ALTER TABLE SyncOutbox ADD COLUMN NextRetryAt TEXT NULL;";
                    await alterCmd.ExecuteNonQueryAsync(ct);
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode == 1 &&
                                                  ex.Message.Contains("duplicate column name", StringComparison.OrdinalIgnoreCase))
                {
                    // Колонка уже добавлена параллельным процессом
                }
            }

            await using var commitCmd = conn.CreateCommand();
            commitCmd.CommandText = "COMMIT;";
            await commitCmd.ExecuteNonQueryAsync(ct);
        }
        catch
        {
            try
            {
                await using var rollbackCmd = conn.CreateCommand();
                rollbackCmd.CommandText = "ROLLBACK;";
                await rollbackCmd.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch
            {
                // Best-effort rollback
            }
            throw;
        }

        const string indexesSql = """
            CREATE INDEX IF NOT EXISTS IX_SyncOutbox_Status ON SyncOutbox(Status, Id);
            CREATE INDEX IF NOT EXISTS IX_SyncOutbox_Status_NodeId_NextRetryAt ON SyncOutbox(Status, NodeId, NextRetryAt);
            """;

        await using (var idxCmd = conn.CreateCommand())
        {
            idxCmd.CommandText = indexesSql;
            await idxCmd.ExecuteNonQueryAsync(ct);
        }

        _logger.LogDebug("SyncOutbox table and indexes ensured.");
    }

    /// <inheritdoc/>
    public async Task EnqueueAsync(string nodeId, IReadOnlyList<SyncVersionItem> items, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);
        await EnqueueCoreAsync(nodeId, items, conn, transaction: null, ct);
    }

    /// <inheritdoc/>
    public async Task EnqueueAsync(
        string nodeId,
        IReadOnlyList<SyncVersionItem> items,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);
        ArgumentNullException.ThrowIfNull(connection);

        await EnqueueCoreAsync(nodeId, items, connection, transaction, ct);
    }

    private static async Task EnqueueCoreAsync(
        string nodeId,
        IReadOnlyList<SyncVersionItem> items,
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken ct)
    {
        string payloadJson = JsonSerializer.Serialize(items, JsonOpts);

        const string sql = """
            INSERT INTO SyncOutbox (NodeId, PayloadJson, Status, AttemptCount, CreatedAt)
            VALUES (@nodeId, @payload, 0, 0, @createdAt)
            """;

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = sql;

        AddParameter(cmd, "@nodeId", nodeId);
        AddParameter(cmd, "@payload", payloadJson);
        AddParameter(cmd, "@createdAt", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<SyncOutboxEntry>> GetPendingAsync(int limit = 50, CancellationToken ct = default)
        => GetPendingCoreAsync(enabledNodeIds: null, DateTime.UtcNow, limit, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<SyncOutboxEntry>> GetPendingAsync(
        IReadOnlyCollection<string> enabledNodeIds,
        DateTime utcNow,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (enabledNodeIds is null || enabledNodeIds.Count == 0)
            return Task.FromResult<IReadOnlyList<SyncOutboxEntry>>(Array.Empty<SyncOutboxEntry>());

        var distinctNodeIds = enabledNodeIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (distinctNodeIds.Length == 0)
            return Task.FromResult<IReadOnlyList<SyncOutboxEntry>>(Array.Empty<SyncOutboxEntry>());

        return GetPendingCoreAsync(distinctNodeIds, utcNow, limit, ct);
    }

    private async Task<IReadOnlyList<SyncOutboxEntry>> GetPendingCoreAsync(
        IReadOnlyList<string>? enabledNodeIds,
        DateTime utcNow,
        int limit,
        CancellationToken ct)
    {
        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);
        await using var cmd = conn.CreateCommand();

        string nowIso = utcNow.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        cmd.Parameters.AddWithValue("@now", nowIso);
        cmd.Parameters.AddWithValue("@limit", limit);

        string nodeFilter = string.Empty;
        if (enabledNodeIds is not null)
        {
            var paramNames = new string[enabledNodeIds.Count];
            for (int i = 0; i < enabledNodeIds.Count; i++)
            {
                string pName = $"@node{i}";
                paramNames[i] = pName;
                cmd.Parameters.AddWithValue(pName, enabledNodeIds[i]);
            }
            nodeFilter = $"AND o.NodeId IN ({string.Join(", ", paramNames)})";
        }

        // Сохраняем строгий FIFO-порядок внутри каждой ноды: если самая ранняя Pending-запись ноды в backoff,
        // последующие записи этой же ноды не выдаются в обход неё.
        cmd.CommandText = $"""
            SELECT o.Id, o.NodeId, o.PayloadJson, o.AttemptCount, o.Status, o.CreatedAt, o.LastAttemptAt, o.LastError, o.NextRetryAt
            FROM SyncOutbox o
            WHERE o.Status = 0
              {nodeFilter}
              AND (o.NextRetryAt IS NULL OR o.NextRetryAt <= @now)
              AND NOT EXISTS (
                  SELECT 1 FROM SyncOutbox prev
                  WHERE prev.Status = 0
                    AND prev.NodeId = o.NodeId
                    AND prev.Id < o.Id
                    AND prev.NextRetryAt IS NOT NULL
                    AND prev.NextRetryAt > @now
              )
            ORDER BY o.Id
            LIMIT @limit
            """;

        var results = new List<SyncOutboxEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new SyncOutboxEntry
            {
                Id = reader.GetInt64(0),
                NodeId = reader.GetString(1),
                PayloadJson = reader.GetString(2),
                AttemptCount = reader.GetInt32(3),
                Status = (OutboxEntryStatus)reader.GetInt32(4),
                CreatedAt = ParseUtcDate(reader.GetString(5)),
                LastAttemptAt = reader.IsDBNull(6) ? null : ParseUtcDate(reader.GetString(6)),
                LastError = reader.IsDBNull(7) ? null : reader.GetString(7),
                NextRetryAt = reader.IsDBNull(8) ? null : ParseUtcDate(reader.GetString(8))
            });
        }

        return results;
    }

    /// <inheritdoc/>
    public async Task MarkSentAsync(long entryId, CancellationToken ct = default)
    {
        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        const string sql = """
            UPDATE SyncOutbox
            SET Status = 1, LastAttemptAt = @now, NextRetryAt = NULL
            WHERE Id = @id
            """;

        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("@id", entryId);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task RecordFailureAsync(long entryId, string error, int maxRetries = 5, CancellationToken ct = default)
    {
        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        DateTime utcNow = DateTime.UtcNow;

        // Экспоненциальный backoff для попыток 1..5: +2s, +10s, +30s, +120s, +600s
        const string updateSql = """
            UPDATE SyncOutbox
            SET AttemptCount = AttemptCount + 1,
                LastAttemptAt = @now,
                LastError = @error,
                Status = CASE WHEN AttemptCount + 1 >= @maxRetries THEN 2 ELSE 0 END,
                NextRetryAt = CASE
                    WHEN AttemptCount + 1 >= @maxRetries THEN NULL
                    WHEN AttemptCount + 1 = 1 THEN @retry1
                    WHEN AttemptCount + 1 = 2 THEN @retry2
                    WHEN AttemptCount + 1 = 3 THEN @retry3
                    WHEN AttemptCount + 1 = 4 THEN @retry4
                    ELSE @retry5
                END
            WHERE Id = @id
            """;

        await using var cmd = new SqliteCommand(updateSql, conn);
        cmd.Parameters.AddWithValue("@id", entryId);
        cmd.Parameters.AddWithValue("@now", utcNow.ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@maxRetries", maxRetries);
        cmd.Parameters.AddWithValue("@retry1", utcNow.AddSeconds(2).ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@retry2", utcNow.AddSeconds(10).ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@retry3", utcNow.AddSeconds(30).ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@retry4", utcNow.AddSeconds(120).ToString("O", CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("@retry5", utcNow.AddSeconds(600).ToString("O", CultureInfo.InvariantCulture));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<(int SentDeleted, int FailedDeleted)> CleanupOldEntriesAsync(
        int sentRetentionDays,
        int failedRetentionDays,
        CancellationToken ct = default)
    {
        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(_connectionString, ct);

        int sentDeleted = 0;
        if (sentRetentionDays > 0)
        {
            string sentCutoff = DateTime.UtcNow.AddDays(-sentRetentionDays).ToString("O", CultureInfo.InvariantCulture);
            sentDeleted = await DeleteExpiredInBatchesAsync(conn, (int)OutboxEntryStatus.Sent, sentCutoff, ct);
        }

        int failedDeleted = 0;
        if (failedRetentionDays > 0)
        {
            string failedCutoff = DateTime.UtcNow.AddDays(-failedRetentionDays).ToString("O", CultureInfo.InvariantCulture);
            failedDeleted = await DeleteExpiredInBatchesAsync(conn, (int)OutboxEntryStatus.Failed, failedCutoff, ct);
        }

        return (sentDeleted, failedDeleted);
    }

    private static async Task<int> DeleteExpiredInBatchesAsync(
        SqliteConnection conn,
        int status,
        string cutoffIso,
        CancellationToken ct)
    {
        int totalDeleted = 0;
        while (!ct.IsCancellationRequested)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                DELETE FROM SyncOutbox
                WHERE Id IN (
                    SELECT Id FROM SyncOutbox
                    WHERE Status = @status AND COALESCE(LastAttemptAt, CreatedAt) < @cutoff
                    ORDER BY Id
                    LIMIT @batchSize
                );
                """;
            cmd.Parameters.AddWithValue("@status", status);
            cmd.Parameters.AddWithValue("@cutoff", cutoffIso);
            cmd.Parameters.AddWithValue("@batchSize", CleanupBatchSize);

            int affected = await cmd.ExecuteNonQueryAsync(ct);
            totalDeleted += affected;
            if (affected < CleanupBatchSize)
                break;
        }

        return totalDeleted;
    }

    private static DateTime ParseUtcDate(string raw)
        => DateTime.Parse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();

    private static void AddParameter(DbCommand cmd, string name, object value)
    {
        var param = cmd.CreateParameter();
        param.ParameterName = name;
        param.Value = value;
        cmd.Parameters.Add(param);
    }
}
