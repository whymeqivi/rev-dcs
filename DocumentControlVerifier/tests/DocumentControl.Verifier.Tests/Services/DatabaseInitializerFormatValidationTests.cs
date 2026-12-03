using DocumentControl.Verifier.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DocumentControl.Verifier.Tests.Services;

public sealed class DatabaseInitializerFormatValidationTests
{
    [Fact]
    public async Task InitializeAsync_ForeignMasterDatabase_ThrowsDatabaseFormatExceptionWithoutCreatingPublicVersions()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"verifier_foreign_{Guid.NewGuid():N}.db");
        string connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        try
        {
            await using (var conn = new SqliteConnection(connStr))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE Packages (Id INTEGER PRIMARY KEY NOT NULL, Name TEXT NOT NULL);
                    CREATE TABLE Versions (Id INTEGER PRIMARY KEY NOT NULL, PackageId INTEGER NOT NULL);
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            var ex = await Assert.ThrowsAsync<DatabaseFormatException>(() => DatabaseInitializer.InitializeAsync(connStr));

            Assert.Contains(dbPath, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DocumentControl.Verifier", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PublicVersions", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Packages", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Packages", ex.DetectedForeignTables);

            // Убеждаемся, что чужая БД не была загрязнена таблицей PublicVersions
            await using (var verifyConn = new SqliteConnection(connStr))
            {
                await verifyConn.OpenAsync();
                await using var cmd = verifyConn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'PublicVersions';";
                long count = Convert.ToInt64(await cmd.ExecuteScalarAsync());
                Assert.Equal(0L, count);
            }
        }
        finally
        {
            CleanupSqliteFiles(dbPath);
        }
    }

    [Fact]
    public async Task InitializeAsync_PublicVersionsMissingRequiredColumns_ThrowsDatabaseFormatException()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"verifier_badcols_{Guid.NewGuid():N}.db");
        string connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        try
        {
            await using (var conn = new SqliteConnection(connStr))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE PublicVersions (Id INTEGER PRIMARY KEY NOT NULL, PackageName TEXT NOT NULL);";
                await cmd.ExecuteNonQueryAsync();
            }

            var ex = await Assert.ThrowsAsync<DatabaseFormatException>(() => DatabaseInitializer.InitializeAsync(connStr));

            Assert.Contains("DocumentControl.Verifier", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("SyncedAt", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("SyncedAt", ex.MissingColumns);
        }
        finally
        {
            CleanupSqliteFiles(dbPath);
        }
    }

    [Fact]
    public async Task InitializeAsync_CorruptNonSqliteFile_ThrowsDatabaseFormatException()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"verifier_corrupt_{Guid.NewGuid():N}.db");
        string connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        try
        {
            await File.WriteAllTextAsync(dbPath, "NOT A SQLITE FILE AT ALL");

            var ex = await Assert.ThrowsAsync<DatabaseFormatException>(() => DatabaseInitializer.InitializeAsync(connStr));

            Assert.Contains(dbPath, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DocumentControl.Verifier", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.IsType<SqliteException>(ex.InnerException);
        }
        finally
        {
            CleanupSqliteFiles(dbPath);
        }
    }

    [Fact]
    public async Task InitializeAsync_NewEmptyDatabase_CreatesValidSchemaIdempotently()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"verifier_valid_{Guid.NewGuid():N}.db");
        string connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        try
        {
            await DatabaseInitializer.InitializeAsync(connStr);
            await DatabaseInitializer.InitializeAsync(connStr);

            await using var conn = new SqliteConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'PublicVersions';";
            long count = Convert.ToInt64(await cmd.ExecuteScalarAsync());
            Assert.Equal(1L, count);
        }
        finally
        {
            CleanupSqliteFiles(dbPath);
        }
    }

    private static void CleanupSqliteFiles(string dbPath)
    {
        SqliteConnection.ClearAllPools();
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            string path = dbPath + suffix;
            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
                // Best-effort cleanup
            }
        }
    }
}
