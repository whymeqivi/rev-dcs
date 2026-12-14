using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace DocumentControl.Infrastructure.Persistence;

/// <summary>
/// Единый хелпер для открытия SQLite-соединений с гарантированными per-connection PRAGMA
/// и таймаутом ожидания блокировок (Default Timeout=5, busy_timeout=5000).
/// </summary>
public static class SqliteConnectionHelper
{
    public const string ConnectionPragmaSql =
        "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON;";

    /// <summary>
    /// Формирует строку подключения SQLite с DefaultTimeout=5 и private cache (безопасно для WAL).
    /// </summary>
    public static string BuildConnectionString(
        string dbPath,
        SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate,
        bool pooling = true)
    {
        return new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = mode,
            Cache = SqliteCacheMode.Default,
            Pooling = pooling,
            DefaultTimeout = 5
        }.ToString();
    }

    /// <summary>
    /// Асинхронно открывает новое ADO.NET соединение SqliteConnection и применяет стандартные PRAGMA.
    /// </summary>
    public static async Task<SqliteConnection> OpenConfiguredSqliteConnectionAsync(
        string connectionString,
        CancellationToken ct = default)
    {
        var conn = new SqliteConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct);
            await ApplyConnectionPragmasAsync(conn, ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Синхронно применяет per-connection PRAGMA к открытому соединению.
    /// </summary>
    public static void ApplyConnectionPragmas(DbConnection connection)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = ConnectionPragmaSql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Асинхронно применяет per-connection PRAGMA к открытому соединению.
    /// </summary>
    public static async Task ApplyConnectionPragmasAsync(DbConnection connection, CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = ConnectionPragmaSql;
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
