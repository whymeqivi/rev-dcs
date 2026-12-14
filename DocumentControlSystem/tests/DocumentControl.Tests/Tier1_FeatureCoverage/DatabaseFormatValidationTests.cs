using DocumentControl.Application.Common;
using DocumentControl.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public sealed class DatabaseFormatValidationTests
{
    [Fact]
    public async Task InitializeInfrastructureAsync_ForeignVerifierDatabase_ThrowsDatabaseFormatExceptionWithClearMessage()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"dcs_foreign_{Guid.NewGuid():N}.db");
        try
        {
            // Создаём БД формата DocumentControlVerifier (с таблицей PublicVersions вместо Packages/Versions)
            await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE PublicVersions (Id INTEGER PRIMARY KEY NOT NULL, PackageName TEXT NOT NULL);";
                await cmd.ExecuteNonQueryAsync();
            }

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Path"] = dbPath,
                    ["UserActionsLog:IsEnabled"] = "false"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(config);
            services.AddInfrastructure(config, dbPath);

            using var provider = services.BuildServiceProvider();

            var ex = await Assert.ThrowsAsync<DatabaseFormatException>(() => provider.InitializeInfrastructureAsync());

            Assert.Contains(dbPath, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DCS Master", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Packages", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Versions", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("PublicVersions", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Packages", ex.MissingTables);
            Assert.Contains("Versions", ex.MissingTables);
            Assert.Contains("PublicVersions", ex.DetectedForeignTables);
        }
        finally
        {
            CleanupSqliteFiles(dbPath);
        }
    }

    [Fact]
    public async Task InitializeInfrastructureAsync_CorruptNonSqliteFile_ThrowsDatabaseFormatException()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"dcs_corrupt_{Guid.NewGuid():N}.db");
        try
        {
            await File.WriteAllTextAsync(dbPath, "THIS IS NOT A VALID SQLITE DATABASE FILE");

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Path"] = dbPath,
                    ["UserActionsLog:IsEnabled"] = "false"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(config);
            services.AddInfrastructure(config, dbPath);

            using var provider = services.BuildServiceProvider();

            var ex = await Assert.ThrowsAsync<DatabaseFormatException>(() => provider.InitializeInfrastructureAsync());

            Assert.Contains(dbPath, ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("DCS Master", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.IsType<SqliteException>(ex.InnerException);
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
