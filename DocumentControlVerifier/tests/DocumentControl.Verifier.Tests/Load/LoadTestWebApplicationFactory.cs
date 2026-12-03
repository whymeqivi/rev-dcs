using DocumentControl.Verifier.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DocumentControl.Verifier.Tests.Load;

/// <summary>
/// Изолированная WebApplicationFactory для высоконагрузочных стресс-тестов (Load / Benchmark).
/// Настроена на максимальную производительность SQLite WAL и подавление избыточного Console I/O.
/// </summary>
public sealed class LoadTestWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _tempDbPath;
    private readonly string _connectionString;

    public LoadTestWebApplicationFactory()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"verifier_load_{Guid.NewGuid():N}.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _tempDbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public string TempDbPath => _tempDbPath;
    public string ConnectionString => _connectionString;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");

        // Подавляем подробный логгинг в консоль во время стресс-тестов (10 000+ запросов),
        // чтобы исключить синхронную блокировку Windows Console Stdout.
        builder.ConfigureLogging(logging =>
        {
            logging.ClearProviders();
            logging.SetMinimumLevel(LogLevel.Error);
        });

        builder.ConfigureAppConfiguration((ctx, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = _tempDbPath,
                ["Logging:LogLevel:Default"] = "Error",
                ["Logging:LogLevel:Microsoft"] = "Error",
                ["Logging:LogLevel:Microsoft.AspNetCore"] = "Error",
                ["Logging:LogLevel:DocumentControl"] = "Error",
                ["Serilog:MinimumLevel:Default"] = "Error",
                ["Serilog:MinimumLevel:Override:DocumentControl"] = "Error",
                ["Serilog:MinimumLevel:Override:Microsoft"] = "Error"
            });
        });
    }

    /// <summary>
    /// Обеспечивает наличие записей 45 (актуальная) и 44 (аннулированная) для прогретого кэша.
    /// </summary>
    public async Task EnsureWarmDataAsync()
    {
        using var scope = Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();

        var existing45 = await repo.GetByIdAsync(45);
        if (existing45 is null)
        {
            await repo.UpsertAsync(new PublicVersion
            {
                Id = 45,
                PackageName = "71-СВСиУ",
                SequenceNumber = 2,
                RawSourceName = "С-79-РД-СВСиУ4.14 Оп6С3.dwg",
                IsFolder = false,
                Status = 1, // Actual
                PublishedAt = new DateTime(2026, 11, 11, 15, 41, 16, DateTimeKind.Utc),
                FileSizeBytes = 39343778,
                FileHashSha256 = "b7a2d89f1c4e7f3b5e9a2d89f1c4e7f3b5e9a2d89f1c4e7f3b5e9a2d89f1c4e7",
                Note = "Актуальная рабочая документация",
                SyncedAt = DateTime.UtcNow
            });
        }

        var existing44 = await repo.GetByIdAsync(44);
        if (existing44 is null)
        {
            await repo.UpsertAsync(new PublicVersion
            {
                Id = 44,
                PackageName = "71-СВСиУ",
                SequenceNumber = 1,
                RawSourceName = "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf",
                IsFolder = false,
                Status = 2, // Obsolete
                PublishedAt = new DateTime(2026, 11, 11, 10, 26, 59, DateTimeKind.Utc),
                ObsoletedAt = new DateTime(2026, 11, 11, 15, 41, 49, DateTimeKind.Utc),
                SupersededById = 45,
                FileSizeBytes = 21354990,
                FileHashSha256 = "aa65a4821ecb316231327471fbc545aafc136a5620c1bd3e72efcad2a79ebec6",
                Note = "Заменена на версию 000045",
                SyncedAt = DateTime.UtcNow
            });
        }
    }

    /// <summary>
    /// Высокопроизводительная транзакционная пакетная вставка N записей в SQLite (до 10 000 записей <100мс)
    /// для тестирования чистого чтения SQLite WAL без кэша.
    /// </summary>
    public async Task SeedBatchAsync(int startId, int count)
    {
        // Гарантируем запуск хоста и инициализацию схемы БД
        _ = Services;
        await DatabaseInitializer.InitializeAsync(_connectionString);

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();

        const string insertSql = """
            INSERT OR REPLACE INTO PublicVersions
                (Id, PackageName, SequenceNumber, RawSourceName, IsFolder,
                 Status, PublishedAt, ObsoletedAt, SupersededById,
                 FileHashSha256, FileSizeBytes, Note, SyncedAt)
            VALUES
                (@Id, @PackageName, @SequenceNumber, @RawSourceName, @IsFolder,
                 @Status, @PublishedAt, NULL, NULL,
                 @FileHashSha256, @FileSizeBytes, @Note, @SyncedAt);
            """;

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = insertSql;

        var pId = cmd.Parameters.Add("@Id", SqliteType.Integer);
        var pPackageName = cmd.Parameters.Add("@PackageName", SqliteType.Text);
        var pSequenceNumber = cmd.Parameters.Add("@SequenceNumber", SqliteType.Integer);
        var pRawSourceName = cmd.Parameters.Add("@RawSourceName", SqliteType.Text);
        var pIsFolder = cmd.Parameters.Add("@IsFolder", SqliteType.Integer);
        var pStatus = cmd.Parameters.Add("@Status", SqliteType.Integer);
        var pPublishedAt = cmd.Parameters.Add("@PublishedAt", SqliteType.Text);
        var pHash = cmd.Parameters.Add("@FileHashSha256", SqliteType.Text);
        var pSize = cmd.Parameters.Add("@FileSizeBytes", SqliteType.Integer);
        var pNote = cmd.Parameters.Add("@Note", SqliteType.Text);
        var pSyncedAt = cmd.Parameters.Add("@SyncedAt", SqliteType.Text);

        string nowIso = DateTime.UtcNow.ToString("O");

        for (int i = 0; i < count; i++)
        {
            int currentId = startId + i;
            pId.Value = currentId;
            pPackageName.Value = $"PKG-LOAD-{(currentId % 50):D3}";
            pSequenceNumber.Value = (currentId % 5) + 1;
            pRawSourceName.Value = $"DRAWING-REV-{currentId:D6}.pdf";
            pIsFolder.Value = 0;
            pStatus.Value = 1; // Actual
            pPublishedAt.Value = nowIso;
            pHash.Value = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
            pSize.Value = 1048576 + currentId;
            pNote.Value = $"Load test seeded record #{currentId}";
            pSyncedAt.Value = nowIso;

            await cmd.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
        {
            SqliteConnection.ClearAllPools();
            TryDeleteFile(_tempDbPath);
            TryDeleteFile($"{_tempDbPath}-wal");
            TryDeleteFile($"{_tempDbPath}-shm");
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }
}
