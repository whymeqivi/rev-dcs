using System.Data;
using System.Text.Json;
using DocumentControl.Application.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace DocumentControl.Infrastructure.Sync;

/// <summary>
/// SQLite-backed sync outbox service. Uses raw ADO.NET (no EF Core) for performance.
/// The SyncOutbox table is owned by the Worker process only.
/// </summary>
public sealed class SyncOutboxService : ISyncOutboxService
{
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

        string dbPath = DocumentControl.Application.Common.AppPathResolver.ResolveDatabasePath(configuration["Database:Path"]);

        _connectionString = $"Data Source={dbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=True";
    }

    /// <inheritdoc/>
    public async Task EnsureTableAsync(CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string ddl = """
            CREATE TABLE IF NOT EXISTS SyncOutbox (
                Id          INTEGER PRIMARY KEY AUTOINCREMENT,
                NodeId      TEXT    NOT NULL,
                PayloadJson TEXT    NOT NULL,
                Status      INTEGER NOT NULL DEFAULT 0,
                AttemptCount INTEGER NOT NULL DEFAULT 0,
                CreatedAt   TEXT    NOT NULL,
                LastAttemptAt TEXT,
                LastError   TEXT
            );
            CREATE INDEX IF NOT EXISTS IX_SyncOutbox_Status ON SyncOutbox(Status, Id);
            """;

        await using var cmd = new SqliteCommand(ddl, conn);
        await cmd.ExecuteNonQueryAsync(ct);

        _logger.LogDebug("SyncOutbox table ensured.");
    }

    /// <inheritdoc/>
    public async Task EnqueueAsync(string nodeId, IReadOnlyList<SyncVersionItem> items, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nodeId);

        string payloadJson = JsonSerializer.Serialize(items, JsonOpts);

        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            INSERT INTO SyncOutbox (NodeId, PayloadJson, Status, AttemptCount, CreatedAt)
            VALUES (@nodeId, @payload, 0, 0, @createdAt)
            """;

        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("@nodeId", nodeId);
        cmd.Parameters.AddWithValue("@payload", payloadJson);
        cmd.Parameters.AddWithValue("@createdAt", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SyncOutboxEntry>> GetPendingAsync(int limit = 50, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            SELECT Id, NodeId, PayloadJson, AttemptCount, Status, CreatedAt, LastAttemptAt, LastError
            FROM SyncOutbox
            WHERE Status = 0
            ORDER BY Id
            LIMIT @limit
            """;

        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("@limit", limit);

        var results = new List<SyncOutboxEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new SyncOutboxEntry
            {
                Id           = reader.GetInt64(0),
                NodeId       = reader.GetString(1),
                PayloadJson  = reader.GetString(2),
                AttemptCount = reader.GetInt32(3),
                Status       = (OutboxEntryStatus)reader.GetInt32(4),
                CreatedAt    = DateTime.Parse(reader.GetString(5)),
                LastAttemptAt = reader.IsDBNull(6) ? null : DateTime.Parse(reader.GetString(6)),
                LastError    = reader.IsDBNull(7) ? null : reader.GetString(7)
            });
        }

        return results;
    }

    /// <inheritdoc/>
    public async Task MarkSentAsync(long entryId, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        const string sql = """
            UPDATE SyncOutbox
            SET Status = 1, LastAttemptAt = @now
            WHERE Id = @id
            """;

        await using var cmd = new SqliteCommand(sql, conn);
        cmd.Parameters.AddWithValue("@id", entryId);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    /// <inheritdoc/>
    public async Task RecordFailureAsync(long entryId, string error, int maxRetries = 5, CancellationToken ct = default)
    {
        await using var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct);

        // First increment attempt count and update last error
        const string updateSql = """
            UPDATE SyncOutbox
            SET AttemptCount = AttemptCount + 1,
                LastAttemptAt = @now,
                LastError = @error,
                Status = CASE WHEN AttemptCount + 1 >= @maxRetries THEN 2 ELSE 0 END
            WHERE Id = @id
            """;

        await using var cmd = new SqliteCommand(updateSql, conn);
        cmd.Parameters.AddWithValue("@id", entryId);
        cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("@error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@maxRetries", maxRetries);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
