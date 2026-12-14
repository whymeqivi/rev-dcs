using System.Data;
using System.Data.Common;
using DocumentControl.Application.Common;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Services;
using DocumentControl.Application.Sync;
using DocumentControl.Infrastructure.FileSystem;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Infrastructure.Services;
using DocumentControl.Infrastructure.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DocumentControl.Infrastructure;

/// <summary>
/// Extension method to register all infrastructure services.
/// Called from Web and Worker Program.cs.
/// </summary>
public static class InfrastructureServiceExtensions
{
    private static readonly SqlitePragmaConnectionInterceptor PragmaInterceptor = new();
    private static readonly SemaphoreSlim InitLock = new(1, 1);

    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        string dbPath)
    {
        // Database
        services.AddDbContext<AppDbContext>(options =>
            options.UseSqlite(SqliteConnectionHelper.BuildConnectionString(dbPath))
                   .AddInterceptors(PragmaInterceptor));

        services.AddScoped<IApplicationDbContext>(sp =>
            sp.GetRequiredService<AppDbContext>());

        // Options
        services.Configure<SecurityOptions>(
            configuration.GetSection(SecurityOptions.SectionName));
        services.Configure<FileMonitorOptions>(
            configuration.GetSection(FileMonitorOptions.SectionName));
        services.Configure<WorkerOptions>(
            configuration.GetSection(WorkerOptions.SectionName));
        services.Configure<StampOptions>(
            configuration.GetSection(StampOptions.SectionName));
        services.Configure<StorageOptions>(
            configuration.GetSection(StorageOptions.SectionName));
        services.Configure<UserActionsLogOptions>(
            configuration.GetSection(UserActionsLogOptions.SectionName));
        services.Configure<TimeDisplayOptions>(
            configuration.GetSection(TimeDisplayOptions.SectionName));
        services.Configure<VerifierNodesOptions>(configuration);
        var initialNodesOptions = configuration.Get<VerifierNodesOptions>() ?? new VerifierNodesOptions();
        var startupLoopbackAuthorities = new HashSet<string>(
            (initialNodesOptions.VerifierNodes ?? new List<VerifierNodeConfig>())
                .Where(n => VerifierNodeUrlValidator.IsLoopbackBaseUrl(n.BaseUrl))
                .Select(n => VerifierNodeUrlValidator.TryGetNormalizedAuthority(n.BaseUrl))
                .Where(a => !string.IsNullOrEmpty(a))!,
            StringComparer.OrdinalIgnoreCase);

        services.PostConfigure<VerifierNodesOptions>(options =>
        {
            if (options.VerifierNodes != null)
            {
                options.VerifierNodes = options.VerifierNodes
                    .Where(n => !string.IsNullOrWhiteSpace(n.Id))
                    .GroupBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();
            }

            options.AllowLoopbackNodes = options.AllowLoopbackNodes ||
                                         configuration.GetValue<bool>("VerifierNodes:AllowLoopbackNodes", false);
            options.StartupAllowedLoopbackAuthorities = startupLoopbackAuthorities;
        });

        // Application services
        services.AddScoped<IPathValidator, PathValidatorService>();
        services.AddScoped<IPackageService, PackageService>();
        services.AddScoped<IVersionService, VersionService>();
        services.AddScoped<IBatchRegistrationService, BatchRegistrationService>();
        services.AddSingleton<IPdfQrStampService, DocumentControl.Infrastructure.Pdf.PdfQrStampService>();

        // File monitor (singleton — one watcher per process)
        services.AddSingleton<ChangeTrackingService>();
        services.AddSingleton<IChangeTrackingService>(sp =>
            sp.GetRequiredService<ChangeTrackingService>());
        services.AddSingleton<FileSystemMonitorService>();
        services.AddSingleton<IFileSystemMonitorService>(sp =>
            sp.GetRequiredService<FileSystemMonitorService>());

        // Output Storage Service (singleton — network availability probe & path resolver)
        services.AddSingleton<IOutputStorageService, OutputStorageService>();

        // Security & Ed25519 cryptography + RBAC Auth + Backup + Audit
        services.AddSecurityServices(configuration);
        services.AddSingleton<IUserAuthService, UserAuthService>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<IUserActionAuditService, UserActionAuditService>();

        // Synchronization (M-10: disable automatic HTTP redirects to prevent SSRF redirect bypass)
        services.AddHttpClient<IVerifierSyncClient, VerifierSyncClient>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false
            });
        services.AddSingleton<ISyncOutboxService, SyncOutboxService>();
        services.AddScoped<INodeSyncService, NodeSyncService>();

        return services;
    }

    /// <summary>
    /// Applies pending EF Core migrations and starts the file system monitor.
    /// Call this after the service provider is built (app.Services).
    /// </summary>
    public static async Task InitializeInfrastructureAsync(this IServiceProvider services)
    {
        await InitLock.WaitAsync();
        try
        {
            // Ensure tables exist and validate DCS Master schema
            using var scope = services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            string dbPath = ResolveDatabaseDisplayPath(db);

            try
            {
                await db.Database.EnsureCreatedAsync();
                await ValidateMasterDatabaseSchemaAsync(db, dbPath);

                // Оптимизация SQLite под многопроцессную параллельную работу Web + Worker
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL;");
            }
            catch (DatabaseFormatException)
            {
                throw;
            }
            catch (SqliteException ex)
            {
                throw new DatabaseFormatException(
                    $"Файл базы данных '{dbPath}' повреждён или не является корректной БД SQLite формата DCS Master: {ex.Message}",
                    databasePath: dbPath,
                    innerException: ex);
            }

            // Безопасное добавление новых колонок без генерации ошибок EF Core
            await EnsureColumnsExistAsync(db, "Packages", new()
            {
                ["Note"] = "TEXT",
                ["CreatedBy"] = "TEXT"
            });

            await EnsureColumnsExistAsync(db, "Versions", new()
            {
                ["Note"] = "TEXT",
                ["FileHashSha256"] = "TEXT",
                ["FileSizeBytes"] = "INTEGER",
                ["CreatedBy"] = "TEXT",
                ["ObsoletedAt"] = "TEXT"
            });

            // Гарантия уникальности пути комплекта на уровне БД (защита от гонок и повторной отправки формы)
            try
            {
                await db.Database.ExecuteSqlRawAsync(
                    "CREATE UNIQUE INDEX IF NOT EXISTS IX_Packages_FolderPath ON Packages(FolderPath);");
            }
            catch
            {
                // Игнорируем ошибку при наличии исторических дубликатов в БД
            }

            // Индексы для мгновенного старта и постраничного реестра на больших БД (2M+ версий)
            await db.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS IX_Versions_PackageId_Status ON Versions(PackageId, Status);");
            await db.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS IX_Packages_CreatedAt ON Packages(CreatedAt);");

            // Самовосстановление целостности: если у комплекта нет Actual-версий из-за сбоя
            // кандидатной версии (но последняя выпущенная версия НЕ была намеренно отозвана Canceled),
            // возвращаем последнюю валидную версию в статус Actual.
            // Сначала отбираем только ID проблемных комплектов через покрывающий индекс IX_Versions_PackageId_Status.
            var inconsistentIds = await db.Packages
                .Where(p => p.Status == Domain.Enums.PackageStatus.Active
                         && !p.Versions.Any(v => v.Status == Domain.Enums.VersionStatus.Actual)
                         && p.Versions.Any(v => v.Status == Domain.Enums.VersionStatus.Obsolete)
                         && !p.Versions.Any(vc => vc.Status == Domain.Enums.VersionStatus.Canceled
                                               && !p.Versions.Any(vo => vo.Status == Domain.Enums.VersionStatus.Obsolete
                                                                     && vo.SequenceNumber > vc.SequenceNumber)))
                .Select(p => p.PackageId)
                .ToListAsync();

            if (inconsistentIds.Count > 0)
            {
                var inconsistentPackages = await db.Packages
                    .Include(p => p.Versions)
                    .Where(p => inconsistentIds.Contains(p.PackageId))
                    .ToListAsync();

                foreach (var pkg in inconsistentPackages)
                {
                    pkg.RestoreLatestValidVersionIfNoneActual();
                }
                await db.SaveChangesAsync();
            }

            // Start file monitor
            var monitor = services.GetRequiredService<FileSystemMonitorService>();
            monitor.Start();

            // Ensure SyncOutbox table, columns (NextRetryAt), and indexes exist at startup
            var outbox = services.GetRequiredService<ISyncOutboxService>();
            await outbox.EnsureTableAsync();

            // Ensure RBAC Users table and default role accounts exist at startup
            var userAuth = services.GetRequiredService<IUserAuthService>();
            await userAuth.EnsureSeededAsync();

            // Validate Ed25519 key and strict OS file permissions at startup
            var keyProvider = services.GetRequiredService<DocumentControl.Application.Security.IEd25519KeyProvider>();
            _ = keyProvider.GetPrivateKeyBytes();
        }
        finally
        {
            InitLock.Release();
        }
    }

    private static string ResolveDatabaseDisplayPath(AppDbContext db)
    {
        try
        {
            string? connStr = db.Database.GetConnectionString();
            if (!string.IsNullOrWhiteSpace(connStr))
            {
                var builder = new SqliteConnectionStringBuilder(connStr);
                if (!string.IsNullOrWhiteSpace(builder.DataSource))
                    return builder.DataSource;
            }
        }
        catch
        {
            // Fallback to DbConnection.DataSource below
        }

        try
        {
            string dataSource = db.Database.GetDbConnection().DataSource;
            if (!string.IsNullOrWhiteSpace(dataSource))
                return dataSource;
        }
        catch
        {
            // Ignore
        }

        return "<unknown>";
    }

    private static async Task ValidateMasterDatabaseSchemaAsync(AppDbContext db, string dbPath)
    {
        await db.Database.OpenConnectionAsync();
        var conn = db.Database.GetDbConnection();

        var existingTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';";
            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (!reader.IsDBNull(0))
                {
                    existingTables.Add(reader.GetString(0));
                }
            }
        }

        string[] requiredTables = ["Packages", "Versions"];
        var missingTables = requiredTables
            .Where(t => !existingTables.Contains(t))
            .ToList();

        if (missingTables.Count == 0)
            return;

        string[] knownMasterTables = ["Packages", "Versions", "Users", "SyncOutbox", "__EFMigrationsHistory"];
        var knownSet = new HashSet<string>(knownMasterTables, StringComparer.OrdinalIgnoreCase);
        var foreignTables = existingTables
            .Where(t => !knownSet.Contains(t))
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string foreignInfo = foreignTables.Count > 0
            ? $" Обнаружены сторонние таблицы: {string.Join(", ", foreignTables)}"
              + (existingTables.Contains("PublicVersions")
                  ? " (похоже на БД DocumentControlVerifier)."
                  : ".")
            : " Таблицы в файле БД отсутствуют.";

        string message =
            $"База данных по пути '{dbPath}' не соответствует формату DCS Master: " +
            $"отсутствуют обязательные таблицы ({string.Join(", ", missingTables)}).{foreignInfo} " +
            "Укажите корректный путь к БД DCS Master в настройках (Database:Path) или удалите несовместимый файл для автоматического создания чистой БД.";

        throw new DatabaseFormatException(
            message,
            databasePath: dbPath,
            missingTables: missingTables,
            detectedForeignTables: foreignTables);
    }

    private static async Task EnsureColumnsExistAsync(AppDbContext db, string table, Dictionary<string, string> columns)
    {
        try
        {
            await db.Database.OpenConnectionAsync();
            var conn = db.Database.GetDbConnection();

            var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA table_info({table});";
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    // Колонка 1 в PRAGMA table_info — это имя столбца (name)
                    existingColumns.Add(reader.GetString(1));
                }
            }

            foreach (var (colName, colType) in columns)
            {
                if (!existingColumns.Contains(colName))
                {
                    using var alterCmd = conn.CreateCommand();
                    alterCmd.CommandText = $"ALTER TABLE {table} ADD COLUMN {colName} {colType};";
                    await alterCmd.ExecuteNonQueryAsync();
                }
            }
        }
        catch
        {
            // Игнорируем ошибки при параллельной инициализации
        }
    }
}
