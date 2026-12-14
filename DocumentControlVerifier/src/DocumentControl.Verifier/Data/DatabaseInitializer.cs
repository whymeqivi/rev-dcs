namespace DocumentControl.Verifier.Data;

using Microsoft.Data.Sqlite;

/// <summary>
/// Сервис инициализации структуры базы данных и применения PRAGMA-директив SQLite.
/// 
/// ПАСПОРТ КЛАССА:
/// Назначение: Инициализация файла базы данных при холодном старте приложения
/// без использования Entity Framework Core (100% чистый Microsoft.Data.Sqlite).
/// 
/// Выполняет:
/// 1. Применение PRAGMA-директив отказоустойчивости (WAL, synchronous=NORMAL, busy_timeout=5000).
/// 2. Идемпотентное создание таблицы PublicVersions (CREATE TABLE IF NOT EXISTS).
/// 3. Создание индекса IX_PublicVersions_Status для ускорения выборок по статусу.
/// 
/// РИСКИ И МЕРЫ ЗАЩИТЫ:
/// - Concurrency: Несколько экземпляров или потоков могут одновременно вызвать инициализацию.
///   SQLite транзакционно защищает системный каталог sqlite_master.
///   Директива IF NOT EXISTS гарантирует отсутствие ошибок дублирования схемы.
/// - SQL Injection (CWE-89): Все DDL-запросы являются жестко зашитыми строковыми константами.
///   Пользовательские или внешние данные в DDL не используются.
/// </summary>
public static class DatabaseInitializer
{
    private static readonly string[] ExpectedPublicVersionsColumns =
    [
        "Id",
        "PackageName",
        "SequenceNumber",
        "RawSourceName",
        "IsFolder",
        "Status",
        "PublishedAt",
        "ObsoletedAt",
        "SupersededById",
        "FileHashSha256",
        "FileSizeBytes",
        "Note",
        "SyncedAt"
    ];

    public static string BuildConnectionString(string dbPath) =>
        new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true,
            ForeignKeys = false,
            DefaultTimeout = 5
        }.ToString();

    public static async Task<SqliteConnection> OpenConfiguredSqliteConnectionAsync(string connectionString, CancellationToken ct = default)
    {
        var csBuilder = new SqliteConnectionStringBuilder(connectionString);
        if (!connectionString.Contains("Default Timeout", StringComparison.OrdinalIgnoreCase) &&
            !connectionString.Contains("Command Timeout", StringComparison.OrdinalIgnoreCase))
        {
            csBuilder.DefaultTimeout = 5;
        }

        var connection = new SqliteConnection(csBuilder.ToString());
        try
        {
            await connection.OpenAsync(ct);

            await using var pragmaCmd = connection.CreateCommand();
            pragmaCmd.CommandText = """
                PRAGMA busy_timeout = 5000;
                PRAGMA synchronous = NORMAL;
                """;
            await pragmaCmd.ExecuteNonQueryAsync(ct);

            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public static async Task InitializeAsync(string connectionString, CancellationToken ct = default)
    {
        string dbPath = ResolveDatabaseDisplayPath(connectionString);

        try
        {
            await using var connection = await OpenConfiguredSqliteConnectionAsync(connectionString, ct);

            // 0. Предварительная проверка формата БД (до PRAGMA и CREATE TABLE),
            // чтобы не повредить чужой файл и не падать с Fatal на несовместимой/битой БД.
            var existingTables = await GetExistingUserTablesAsync(connection, ct);
            bool hasPublicVersions = existingTables.Contains("PublicVersions");

            if (!hasPublicVersions && existingTables.Count > 0)
            {
                var foreignTables = existingTables
                    .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                string foreignHint = existingTables.Contains("Packages")
                    ? " (похоже на БД DocumentControlSystem / Master)"
                    : string.Empty;

                throw new DatabaseFormatException(
                    $"База данных по пути '{dbPath}' не соответствует формату DocumentControl.Verifier: " +
                    $"отсутствует обязательная таблица PublicVersions. " +
                    $"Обнаружены сторонние таблицы: {string.Join(", ", foreignTables)}{foreignHint}. " +
                    "Укажите корректный путь к БД Verifier (Database:Path) или удалите несовместимый файл для автоматического создания чистой БД.",
                    databasePath: dbPath,
                    detectedForeignTables: foreignTables);
            }

            if (hasPublicVersions)
            {
                await ValidatePublicVersionsColumnsAsync(connection, dbPath, ct);
            }

            // 1. Применение оптимизаций SQLite для многопоточного параллельного чтения
            // Примечание: foreign_keys намеренно отключены (OFF), так как при пакетной синхронизации
            // (пачками по 500 записей) SupersededById может ссылаться на версию из следующей пачки,
            // а также чтобы при перезаписи записей не срабатывал каскад ON DELETE SET NULL.
            const string pragmaSql = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;
                PRAGMA wal_autocheckpoint = 1000;
                PRAGMA foreign_keys = OFF;
                PRAGMA temp_store = MEMORY;
                """;

            await using (var pragmaCmd = connection.CreateCommand())
            {
                pragmaCmd.CommandText = pragmaSql;
                await pragmaCmd.ExecuteNonQueryAsync(ct);
            }

            // 2. Создание таблицы публичного реестра
            // ID6... (INTEGER PRIMARY KEY, без AUTOINCREMENT)
            const string schemaSql = """
                CREATE TABLE IF NOT EXISTS PublicVersions (
                    Id INTEGER PRIMARY KEY NOT NULL,
                    PackageName TEXT NOT NULL,
                    SequenceNumber INTEGER NOT NULL,
                    RawSourceName TEXT NOT NULL,
                    IsFolder INTEGER NOT NULL,
                    Status INTEGER NOT NULL,
                    PublishedAt TEXT NOT NULL,
                    ObsoletedAt TEXT NULL,
                    SupersededById INTEGER NULL,
                    FileHashSha256 TEXT NULL,
                    FileSizeBytes INTEGER NULL,
                    Note TEXT NULL,
                    SyncedAt TEXT NOT NULL,
                    FOREIGN KEY (SupersededById) REFERENCES PublicVersions(Id) ON DELETE SET NULL
                );

                CREATE INDEX IF NOT EXISTS IX_PublicVersions_Status ON PublicVersions(Status);

                CREATE TABLE IF NOT EXISTS UsedNonces (
                    Nonce TEXT PRIMARY KEY,
                    ExpiresAt INTEGER NOT NULL
                );

                CREATE INDEX IF NOT EXISTS IX_UsedNonces_ExpiresAt ON UsedNonces(ExpiresAt);
                """;

            await using (var schemaCmd = connection.CreateCommand())
            {
                schemaCmd.CommandText = schemaSql;
                await schemaCmd.ExecuteNonQueryAsync(ct);
            }

            // Финальная проверка наличия ожидаемых колонок PublicVersions
            await ValidatePublicVersionsColumnsAsync(connection, dbPath, ct);
        }
        catch (DatabaseFormatException)
        {
            throw;
        }
        catch (SqliteException ex)
        {
            throw new DatabaseFormatException(
                $"Файл базы данных '{dbPath}' повреждён или не является корректной БД SQLite формата DocumentControl.Verifier: {ex.Message}",
                databasePath: dbPath,
                innerException: ex);
        }
    }

    private static string ResolveDatabaseDisplayPath(string connectionString)
    {
        try
        {
            var builder = new SqliteConnectionStringBuilder(connectionString);
            if (!string.IsNullOrWhiteSpace(builder.DataSource))
                return builder.DataSource;
        }
        catch
        {
            // Ignore malformed connection string
        }

        return "<unknown>";
    }

    private static async Task<HashSet<string>> GetExistingUserTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (!reader.IsDBNull(0))
            {
                tables.Add(reader.GetString(0));
            }
        }
        return tables;
    }

    private static async Task ValidatePublicVersionsColumnsAsync(SqliteConnection connection, string dbPath, CancellationToken ct)
    {
        var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "PRAGMA table_info(PublicVersions);";
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                if (!reader.IsDBNull(1))
                {
                    existingColumns.Add(reader.GetString(1));
                }
            }
        }

        var missingColumns = ExpectedPublicVersionsColumns
            .Where(col => !existingColumns.Contains(col))
            .ToList();

        if (missingColumns.Count > 0)
        {
            throw new DatabaseFormatException(
                $"База данных по пути '{dbPath}' не соответствует формату DocumentControl.Verifier: " +
                $"в таблице PublicVersions отсутствуют обязательные колонки ({string.Join(", ", missingColumns)}).",
                databasePath: dbPath,
                missingColumns: missingColumns);
        }
    }

    internal static string ResolveDbPath(IConfiguration configuration)
    {
        string raw = configuration["Database:Path"] ?? "data/public_registry.db";

        string fullPath = Path.IsPathRooted(raw)
            ? raw
            : Path.GetFullPath(Path.Combine(GetSharedVerifierRoot(), raw));

        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        return fullPath;
    }

    private static string GetSharedVerifierRoot()
    {
        string?[] startDirs = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
        foreach (var start in startDirs)
        {
            string? dir = start;
            for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "DocumentControlVerifier.slnx")) ||
                    Directory.Exists(Path.Combine(dir, "src", "DocumentControl.Verifier")))
                {
                    return dir;
                }
                dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }
        return AppContext.BaseDirectory;
    }
}
