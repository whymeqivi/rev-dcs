using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocumentControl.Application.Common;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DocumentControl.Configurator.Modules;

/// <summary>
/// Модуль управления базой данных SQLite, её инициализации, обслуживания,
/// резервного копирования и восстановления.
/// </summary>
internal static class DatabaseModule
{
    private const int MaxConfigEntryBytes = 5 * 1024 * 1024;
    private const int MaxKeyEntryBytes = 4096;

    public static void MenuDatabase(string webPath, string workerPath, string repoRoot)
    {
        while (true)
        {
            try { Console.Clear(); } catch { }
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("===============================================================");
            Console.WriteLine("               БАЗА ДАННЫХ И ОБСЛУЖИВАНИЕ                      ");
            Console.WriteLine("===============================================================");
            Console.ResetColor();

            string? configuredDbPath = null;
            string errorTtl = "24";
            string p = File.Exists(workerPath) ? workerPath : webPath;
            if (File.Exists(p))
            {
                try
                {
                    var doc = JsonNode.Parse(File.ReadAllText(p));
                    configuredDbPath = doc?["Database"]?["Path"]?.ToString();
                    errorTtl = doc?["Worker"]?["ErrorTtlHours"]?.ToString() ?? "24";
                }
                catch { }
            }
            string dbPath = AppPathResolver.ResolveDatabasePath(configuredDbPath);

            Console.WriteLine($"  Путь к SQLite файлу     : {dbPath}");
            Console.WriteLine($"  Время жизни ошибок (TTL): {errorTtl} ч.");
            Console.WriteLine();
            Console.WriteLine("  1. Инициализировать / проверить структуру и целостность БД SQLite");
            Console.WriteLine("  2. Настроить время хранения ошибок в БД (Worker:ErrorTtlHours)");
            Console.WriteLine("  3. Изменить путь к файлу базы данных (Database:Path)");
            Console.WriteLine("  0. Назад в главное меню");
            Console.WriteLine();
            Console.Write("Выберите действие [0-3]: ");

            var choice = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(choice) || choice == "0") return;

            switch (choice)
            {
                case "1":
                    InitializeDatabase(webPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "2":
                    ConfigureErrorTtlHours(webPath, workerPath);
                    break;
                case "3":
                    ConfigureDatabasePath(webPath, workerPath);
                    break;
                default:
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Неизвестный пункт меню.");
                    Console.ResetColor();
                    Thread.Sleep(800);
                    break;
            }
        }
    }

    public static void ConfigureDatabasePath(string webPath, string workerPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── Настройка пути к базе данных SQLite (Database:Path) ───");
        Console.ResetColor();

        string current = "data/document_control.db";
        try
        {
            string p = File.Exists(workerPath) ? workerPath : webPath;
            if (File.Exists(p))
            {
                var doc = JsonNode.Parse(File.ReadAllText(p));
                current = doc?["Database"]?["Path"]?.ToString() ?? current;
            }
        }
        catch { }

        Console.WriteLine($"  Текущий путь: {current}");
        string absExample = OperatingSystem.IsWindows() ? "C:\\Data\\custom.db" : "/var/lib/doccontrol/data/custom.db";
        Console.WriteLine($"  Можно указать абсолютный путь (напр. {absExample}) или относительный (напр. data/document_control.db).");
        Console.WriteLine("  Для сброса на путь по умолчанию введите: default");
        Console.Write("\nВведите новый путь к базе данных (или Enter, чтобы отменить): ");

        var input = Console.ReadLine()?.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(input)) return;

        if (input.Equals("default", StringComparison.OrdinalIgnoreCase))
            input = "data/document_control.db";

        void UpdateDbPath(string path) => ConsoleUiHelper.UpdateConfig(path, doc =>
        {
            if (doc["Database"] is not JsonObject dbSec)
                doc["Database"] = dbSec = new JsonObject();
            dbSec["Path"] = input;
        });

        if (File.Exists(webPath)) UpdateDbPath(webPath);
        if (File.Exists(workerPath)) UpdateDbPath(workerPath);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"[+] Путь к базе данных обновлён для Web и Worker: {input}");
        Console.ResetColor();
        Console.WriteLine("    Перезапустите Web и Worker, чтобы применить новый путь к БД.");
        ConsoleUiHelper.Pause();
    }

    public static void InitializeDatabase(string webPath)
    {
        Console.WriteLine("\nПодключение к SQLite и проверка структуры...");
        try
        {
            string? dbConfigured = null;
            if (File.Exists(webPath))
            {
                var doc = JsonNode.Parse(File.ReadAllText(webPath));
                dbConfigured = doc?["Database"]?["Path"]?.ToString();
            }

            string fullDbPath = AppPathResolver.ResolveDatabasePath(dbConfigured);
            Directory.CreateDirectory(Path.GetDirectoryName(fullDbPath)!);

            bool fileExisted = File.Exists(fullDbPath);
            long fileSizeBytes = fileExisted ? new FileInfo(fullDbPath).Length : 0;

            var optionsBuilder = new DbContextOptionsBuilder<AppDbContext>();
            optionsBuilder.UseSqlite($"Data Source={fullDbPath}");

            using var db = new AppDbContext(optionsBuilder.Options);

            // 1. Создание файла БД и таблиц, если они еще не существовали
            db.Database.EnsureCreated();

            // 2. Применение PRAGMA-оптимизаций для многопроцессной работы (Web + Worker)
            db.Database.ExecuteSqlRaw("PRAGMA journal_mode = WAL;");
            db.Database.ExecuteSqlRaw("PRAGMA synchronous = NORMAL;");
            db.Database.ExecuteSqlRaw("PRAGMA busy_timeout = 5000;");

            // 3. Создание уникального индекса для предотвращения дубликатов комплектов
            try
            {
                db.Database.ExecuteSqlRaw("CREATE UNIQUE INDEX IF NOT EXISTS IX_Packages_FolderPath ON Packages(FolderPath);");
            }
            catch { }

            // 4. Проверка и добавление недостающих колонок схемы (безопасное обновление)
            EnsureConfiguratorColumns(db, "Packages", new() { ["Note"] = "TEXT", ["CreatedBy"] = "TEXT" });
            EnsureConfiguratorColumns(db, "Versions", new()
            {
                ["Note"] = "TEXT",
                ["FileHashSha256"] = "TEXT",
                ["FileSizeBytes"] = "INTEGER",
                ["CreatedBy"] = "TEXT",
                ["ObsoletedAt"] = "TEXT"
            });

            // 5. Инициализация Users через UserAuthService (CSPRNG bootstrap-пароль, MustChangePassword, SecurityStamp)
            UserAdminModule.EnsureUsersTableAndSeedInConfigurator(fullDbPath, announceNewSeed: true);

            // 6. Проверка целостности файла SQLite (PRAGMA integrity_check)
            string integrity = "OK";
            try
            {
                using var cmd = db.Database.GetDbConnection().CreateCommand();
                db.Database.OpenConnection();
                cmd.CommandText = "PRAGMA integrity_check;";
                var res = cmd.ExecuteScalar()?.ToString();
                integrity = string.IsNullOrWhiteSpace(res) ? "OK" : res;
            }
            catch (Exception ex)
            {
                integrity = $"Ошибка: {ex.Message}";
            }

            int totalPackages = db.Packages.Count();
            int activePackages = db.Packages.Count(p => p.Status == PackageStatus.Active);
            int errorPackages = db.Packages.Count(p => p.Status == PackageStatus.Error);
            int totalVersions = db.Versions.Count();

            if (OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol"))
            {
                ConsoleUiHelper.TryChownToServiceUser(fullDbPath);
            }

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("\n[+] База данных SQLite успешно синхронизирована!");
            Console.WriteLine($"    Файл БД          : {fullDbPath}");
            Console.WriteLine($"    Статус файла     : {(fileExisted ? $"Существующий (размер: {fileSizeBytes / 1024.0:F1} КБ)" : "Создан новый")}");
            Console.WriteLine($"    Целостность      : {integrity}");
            Console.WriteLine($"    Комплектов всего : {totalPackages} (активных: {activePackages}, с ошибками: {errorPackages})");
            Console.WriteLine($"    Версий документов: {totalVersions}");
            Console.WriteLine("    Режим WAL / кэш  : PRAGMA WAL активен, таймаут 5000мс");
            Console.WriteLine("    Уникальный индекс: IX_Packages_FolderPath проверен");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка БД: {ex.Message}");
            Console.ResetColor();
        }
    }

    private static void EnsureConfiguratorColumns(AppDbContext db, string table, Dictionary<string, string> columns)
    {
        try
        {
            var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = db.Database.GetDbConnection().CreateCommand();
            db.Database.OpenConnection();
            cmd.CommandText = $"PRAGMA table_info({table});";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) existing.Add(reader.GetString(1));
            reader.Close();

            foreach (var (col, type) in columns)
            {
                if (!existing.Contains(col))
                {
                    using var alter = db.Database.GetDbConnection().CreateCommand();
                    alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {col} {type};";
                    alter.ExecuteNonQuery();
                }
            }
        }
        catch { }
    }

    public static void ConfigureErrorTtlHours(string webPath, string workerPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── Настройка времени жизни ошибок в БД (ErrorTtlHours) ───");
        Console.ResetColor();

        string current = "24";
        try
        {
            var doc = JsonNode.Parse(File.ReadAllText(File.Exists(workerPath) ? workerPath : webPath));
            current = doc?["Worker"]?["ErrorTtlHours"]?.ToString() ?? "24";
        }
        catch { }

        Console.WriteLine($"  Текущее время жизни: {current} ч.");
        Console.WriteLine("  Ошибочные версии и комплекты старше этого времени автоматически удаляются фоновой службой очистки.");
        Console.Write("\nВведите время жизни ошибок в часах [по умолчанию 24]: ");
        var input = Console.ReadLine()?.Trim();
        if (string.IsNullOrWhiteSpace(input)) return;

        if (!int.TryParse(input, out int ttl) || ttl < 1)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] Некорректное число. Значение должно быть целым числом >= 1.");
            Console.ResetColor();
            ConsoleUiHelper.Pause();
            return;
        }

        void UpdateWorker(string path) => ConsoleUiHelper.UpdateConfig(path, doc =>
        {
            if (doc["Worker"] is not JsonObject wObj)
            {
                wObj = new JsonObject();
                doc["Worker"] = wObj;
            }
            wObj["ErrorTtlHours"] = ttl;
        });

        UpdateWorker(webPath);
        UpdateWorker(workerPath);

        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine($"\n[OK] Время жизни ошибок установлено: {ttl} ч.");
        Console.WriteLine("     Для применения изменений перезапустите Web и Worker.");
        Console.ResetColor();
        ConsoleUiHelper.Pause();
    }

    public static string ResolveDatabasePath(string webSettingsPath, string workerSettingsPath)
    {
        string? configuredDb = null;
        string activeConfig = File.Exists(webSettingsPath) ? webSettingsPath : workerSettingsPath;
        if (File.Exists(activeConfig))
        {
            try
            {
                var doc = JsonNode.Parse(File.ReadAllText(activeConfig));
                configuredDb = doc?["Database"]?["Path"]?.ToString();
            }
            catch { }
        }

        return AppPathResolver.ResolveDatabasePath(configuredDb);
    }

    // ══════════════════════════════════════════════════════════════════════
    // 8. РЕЗЕРВНОЕ КОПИРОВАНИЕ И ВОССТАНОВЛЕНИЕ (БД, КОНФИГИ, МАСТЕР-КЛЮЧ)
    // ══════════════════════════════════════════════════════════════════════
    public static void MenuBackupAndRestore(string repoRoot, string webSettingsPath, string workerSettingsPath)
    {
        string backupsDir = ResolveBackupsDirectory(repoRoot);
        try
        {
            if (!Directory.Exists(backupsDir))
                Directory.CreateDirectory(backupsDir);
        }
        catch { }

        while (true)
        {
            try { Console.Clear(); } catch { }
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine("===============================================================");
            Console.WriteLine("   💾 РЕЗЕРВНОЕ КОПИРОВАНИЕ И ВОССТАНОВЛЕНИЕ СИСТЕМЫ (DCS)     ");
            Console.WriteLine("===============================================================");
            Console.ResetColor();

            string dbPath = ResolveDatabasePath(webSettingsPath, workerSettingsPath);
            string keyPath = Ed25519KeyModule.ResolveMasterKeyPath(repoRoot, webSettingsPath, workerSettingsPath);
            string webNodesPath = VerifierNodesModule.ResolveAllConfiguratorNodesPaths(repoRoot, webSettingsPath, workerSettingsPath)
                .FirstOrDefault(File.Exists)
                ?? Path.Combine(Path.GetDirectoryName(webSettingsPath) ?? repoRoot, "nodes.json");

            int existingBackupsCount = 0;
            try
            {
                if (Directory.Exists(backupsDir))
                    existingBackupsCount = Directory.GetFiles(backupsDir, "*.zip").Length;
            }
            catch { }

            Console.WriteLine($"  Каталог резервных копий : {backupsDir} (архивов: {existingBackupsCount})");
            Console.WriteLine($"  База данных SQLite      : {dbPath} [{(File.Exists(dbPath) ? "НАЙДЕНА" : "ОТСУТСТВУЕТ")}]");
            Console.WriteLine($"  Конфигурации            : Web [{(File.Exists(webSettingsPath) ? "OK" : "НЕТ")}], Worker [{(File.Exists(workerSettingsPath) ? "OK" : "НЕТ")}], nodes.json [{(File.Exists(webNodesPath) ? "OK" : "НЕТ")}]");
            Console.WriteLine($"  Приватный мастер-ключ   : {keyPath} [{(File.Exists(keyPath) ? "НАЙДЕН" : "ОТСУТСТВУЕТ")}]");
            Console.WriteLine();
            Console.WriteLine("  1. 💾 Создать полную резервную копию (Онлайн-снимок БД + конфиги + опционально мастер-ключ)");
            Console.WriteLine("  2. 📋 Просмотр списка резервных копий (дата, размер, состав архива)");
            Console.WriteLine("  3. 🔄 Восстановление из резервной копии (только конфиги / только БД / полное)");
            Console.WriteLine("  4. 🗑️ Удаление старых архивов резервных копий");
            Console.WriteLine("  0. 🔙 Назад в главное меню");
            Console.WriteLine();
            Console.Write("Выберите действие [0-4]: ");

            var choice = Console.ReadLine()?.Trim();
            if (string.IsNullOrEmpty(choice) || choice == "0") return;

            switch (choice)
            {
                case "1":
                    CreateFullBackupInConsole(repoRoot, backupsDir, dbPath, webSettingsPath, workerSettingsPath, keyPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "2":
                    ListBackupsInConsole(backupsDir);
                    ConsoleUiHelper.Pause();
                    break;
                case "3":
                    RestoreFromBackupInConsole(repoRoot, backupsDir, dbPath, webSettingsPath, workerSettingsPath, keyPath);
                    ConsoleUiHelper.Pause();
                    break;
                case "4":
                    DeleteBackupsInConsole(backupsDir);
                    ConsoleUiHelper.Pause();
                    break;
                default:
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("Неизвестный пункт меню.");
                    Console.ResetColor();
                    Thread.Sleep(800);
                    break;
            }
        }
    }

    public static string ResolveBackupsDirectory(string repoRoot)
    {
        if (OperatingSystem.IsWindows())
            return @"C:\DocControl\Backups";

        if (Directory.Exists("/var/lib/doccontrol"))
            return "/var/lib/doccontrol/backups";

        return Path.Combine(repoRoot, "data", "backups");
    }

    private static string ResolveTempBackupRoot(string dbPath)
    {
        string dataDir = Path.GetDirectoryName(dbPath) ?? AppPathResolver.GetSharedBaseRoot();
        string tempRoot = Path.Combine(dataDir, "temp_backup");
        KeyPermissionValidator.EnsureSecureDirectory(tempRoot);
        return tempRoot;
    }

    private static void CreateFullBackupInConsole(
        string repoRoot,
        string backupsDir,
        string dbPath,
        string webSettingsPath,
        string workerSettingsPath,
        string keyPath)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("\n─── 💾 Создание полной резервной копии системы ───");
        Console.ResetColor();

        Console.Write("Введите комментарий / метку к резервной копии (Enter — без комментария): ");
        string? label = Console.ReadLine()?.Trim();

        bool includeMasterKey = false;
        if (File.Exists(keyPath))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.Write("Включить резервную копию приватного мастер-ключа dcs_master.key в архив? [y/N]: ");
            Console.ResetColor();
            var keyAns = Console.ReadLine()?.Trim().ToLowerInvariant();
            includeMasterKey = keyAns == "y" || keyAns == "д" || keyAns == "yes";
        }

        Directory.CreateDirectory(backupsDir);
        string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string zipFileName = $"dcs_backup_{timestamp}.zip";
        string zipFilePath = Path.Combine(backupsDir, zipFileName);
        if (File.Exists(zipFilePath))
        {
            zipFileName = $"dcs_backup_{timestamp}_{Guid.NewGuid().ToString("N")[..4]}.zip";
            zipFilePath = Path.Combine(backupsDir, zipFileName);
        }

        string tempRoot = ResolveTempBackupRoot(dbPath);
        string tempDbSnapshot = Path.Combine(tempRoot, $"dcs_online_backup_{Guid.NewGuid():N}.db");
        int packagesCount = 0;
        int versionsCount = 0;

        try
        {
            using var archiveStream = includeMasterKey
                ? KeyPermissionValidator.CreateSecureFileStream(zipFilePath, FileMode.CreateNew)
                : new FileStream(zipFilePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false);

            // 1. Горячий онлайн-бэкап SQLite БД через BackupDatabase
            if (File.Exists(dbPath))
            {
                Console.WriteLine("[1/4] Выполнение горячего онлайн-снимка SQLite БД (BackupDatabase в режиме WAL)...");
                using (var sourceConn = new SqliteConnection($"Data Source={dbPath}"))
                using (var destConn = new SqliteConnection($"Data Source={tempDbSnapshot}"))
                {
                    sourceConn.Open();
                    destConn.Open();
                    sourceConn.BackupDatabase(destConn);

                    try
                    {
                        using var cmdPkg = sourceConn.CreateCommand();
                        cmdPkg.CommandText = "SELECT COUNT(*) FROM Packages;";
                        packagesCount = Convert.ToInt32(cmdPkg.ExecuteScalar());

                        using var cmdVer = sourceConn.CreateCommand();
                        cmdVer.CommandText = "SELECT COUNT(*) FROM Versions;";
                        versionsCount = Convert.ToInt32(cmdVer.ExecuteScalar());
                    }
                    catch { }
                }

                SqliteConnection.ClearAllPools();
                archive.CreateEntryFromFile(tempDbSnapshot, "document_control.db", CompressionLevel.Optimal);
                Console.ForegroundColor = ConsoleColor.Green;
                Console.WriteLine($"      [+] Снимок БД упакован (комплектов: {packagesCount}, версий: {versionsCount}).");
                Console.ResetColor();
            }
            else
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine($"[1/4] [!] Файл БД '{dbPath}' не найден — пропущен.");
                Console.ResetColor();
            }

            // 2. Упаковка конфигурационных файлов
            Console.WriteLine("[2/4] Упаковка конфигурационных файлов (appsettings.json, nodes.json)...");
            if (File.Exists(webSettingsPath))
                archive.CreateEntryFromFile(webSettingsPath, "web_appsettings.json", CompressionLevel.Optimal);

            if (File.Exists(workerSettingsPath))
                archive.CreateEntryFromFile(workerSettingsPath, "worker_appsettings.json", CompressionLevel.Optimal);

            string? nodesSource = VerifierNodesModule.ResolveAllConfiguratorNodesPaths(repoRoot, webSettingsPath, workerSettingsPath)
                .FirstOrDefault(File.Exists);
            if (!string.IsNullOrEmpty(nodesSource) && File.Exists(nodesSource))
                archive.CreateEntryFromFile(nodesSource, "nodes.json", CompressionLevel.Optimal);

            // 3. Опциональная упаковка мастер-ключа
            if (includeMasterKey && File.Exists(keyPath))
            {
                Console.WriteLine("[3/4] Упаковка резервной копии мастер-ключа dcs_master.key...");
                archive.CreateEntryFromFile(keyPath, "dcs_master.key", CompressionLevel.Optimal);
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("      [!] ВНИМАНИЕ: Архив содержит приватный мастер-ключ Ed25519! Храните архив в защищённом месте.");
                Console.ResetColor();
            }
            else
            {
                Console.WriteLine("[3/4] Приватный мастер-ключ dcs_master.key не включён в архив (Zero-Trust по умолчанию).");
            }

            // 4. Запись манифеста backup_manifest.json
            Console.WriteLine("[4/4] Формирование манифеста backup_manifest.json...");
            var manifest = new
            {
                createdAtUtc = DateTime.UtcNow,
                machineName = Environment.MachineName,
                packagesCount,
                versionsCount,
                label = string.IsNullOrWhiteSpace(label) ? null : label,
                includesMasterKey = includeMasterKey && File.Exists(keyPath)
            };

            var manifestEntry = archive.CreateEntry("backup_manifest.json", CompressionLevel.Optimal);
            using (var entryStream = manifestEntry.Open())
            {
                JsonSerializer.Serialize(entryStream, manifest, new JsonSerializerOptions { WriteIndented = true });
            }

            archive.Dispose();
            long finalSize = new FileInfo(zipFilePath).Length;

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("\n[OK] Резервная копия успешно создана!");
            Console.WriteLine($"     Файл   : {zipFilePath}");
            Console.WriteLine($"     Размер : {finalSize / 1024.0:F1} КБ ({finalSize:N0} байт)");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n[-] Ошибка создания резервной копии: {ex.Message}");
            Console.ResetColor();
        }
        finally
        {
            try
            {
                if (File.Exists(tempDbSnapshot))
                    File.Delete(tempDbSnapshot);
            }
            catch { }
        }
    }

    private static List<FileInfo> GetBackupFiles(string backupsDir)
    {
        if (!Directory.Exists(backupsDir))
            return new List<FileInfo>();

        return new DirectoryInfo(backupsDir)
            .GetFiles("*.zip")
            .OrderByDescending(f => f.CreationTimeUtc)
            .ToList();
    }

    private static (List<string> Contents, string Label, int? Packages, int? Versions) InspectBackupArchive(string zipPath)
    {
        var contents = new List<string>();
        string label = "";
        int? pkgs = null;
        int? vers = null;

        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            var entryNames = new HashSet<string>(archive.Entries.Select(e => e.FullName), StringComparer.OrdinalIgnoreCase);

            if (entryNames.Contains("document_control.db")) contents.Add("БД");
            if (entryNames.Contains("web_appsettings.json")) contents.Add("Web-конфиг");
            if (entryNames.Contains("worker_appsettings.json")) contents.Add("Worker-конфиг");
            if (entryNames.Contains("nodes.json")) contents.Add("nodes.json");
            if (entryNames.Contains("dcs_master.key")) contents.Add("🔑 dcs_master.key");

            var manifestEntry = archive.Entries.FirstOrDefault(e =>
                string.Equals(e.FullName, "backup_manifest.json", StringComparison.OrdinalIgnoreCase));
            if (manifestEntry != null)
            {
                byte[] manifestBytes = ReadEntryWithLimit(manifestEntry, MaxConfigEntryBytes);
                var node = JsonNode.Parse(manifestBytes);
                if (node != null)
                {
                    label = (node["label"] ?? node["Label"])?.ToString() ?? "";
                    if (int.TryParse((node["packagesCount"] ?? node["PackagesCount"])?.ToString(), out int p)) pkgs = p;
                    if (int.TryParse((node["versionsCount"] ?? node["VersionsCount"])?.ToString(), out int v)) vers = v;
                }
            }
        }
        catch
        {
            contents.Add("ошибка чтения архива");
        }

        return (contents, label, pkgs, vers);
    }

    private static byte[] ReadEntryWithLimit(ZipArchiveEntry entry, int maxBytes)
    {
        using var src = entry.Open();
        using var ms = new MemoryStream();
        byte[] buffer = new byte[8192];
        int total = 0;
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxBytes)
                throw new InvalidDataException($"Размер записи '{entry.FullName}' превышает допустимый лимит {maxBytes} байт.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    private static void ListBackupsInConsole(string backupsDir)
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine($"\n─── 📋 Список резервных копий в {backupsDir} ───");
        Console.ResetColor();

        var files = GetBackupFiles(backupsDir);
        if (files.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("  (Резервные копии не найдены)");
            Console.ResetColor();
            return;
        }

        for (int i = 0; i < files.Count; i++)
        {
            var f = files[i];
            var (contents, label, pkgs, vers) = InspectBackupArchive(f.FullName);
            string contentsStr = contents.Count > 0 ? string.Join(", ", contents) : "пусто";
            string statsStr = (pkgs.HasValue || vers.HasValue) ? $" [Комплектов: {pkgs ?? 0}, Версий: {vers ?? 0}]" : "";

            Console.ForegroundColor = ConsoleColor.White;
            Console.Write($"  [{i + 1}] {f.Name}");
            Console.ResetColor();
            Console.WriteLine($" — {f.CreationTime:dd.MM.yyyy HH:mm:ss} ({f.Length / 1024.0:F1} КБ)");
            Console.WriteLine($"      Состав : {contentsStr}{statsStr}");
            if (!string.IsNullOrWhiteSpace(label))
                Console.WriteLine($"      Метка  : {label}");
        }
    }

    private static bool TryValidateBackupFilePath(string backupsDir, string filePath, out string validatedFullPath)
    {
        validatedFullPath = "";
        if (string.IsNullOrWhiteSpace(filePath)) return false;

        string fullBackupsDir = Path.GetFullPath(backupsDir);
        if (!fullBackupsDir.EndsWith(Path.DirectorySeparatorChar.ToString()))
            fullBackupsDir += Path.DirectorySeparatorChar;

        string candidate = Path.GetFullPath(filePath);
        if (!candidate.StartsWith(fullBackupsDir, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!candidate.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return false;

        if (Path.GetFileName(candidate) != Path.GetFileName(filePath))
            return false;

        validatedFullPath = candidate;
        return File.Exists(validatedFullPath);
    }

    private static void RestoreFromBackupInConsole(
        string repoRoot,
        string backupsDir,
        string dbPath,
        string webSettingsPath,
        string workerSettingsPath,
        string keyPath)
    {
        var files = GetBackupFiles(backupsDir);
        if (files.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("\n[!] Нет доступных архивов резервных копий для восстановления.");
            Console.ResetColor();
            return;
        }

        ListBackupsInConsole(backupsDir);
        Console.Write($"\nВыберите номер резервной копии для восстановления [1-{files.Count}] (или 0 для отмены): ");
        if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > files.Count)
            return;

        var selectedFile = files[idx - 1];
        if (!TryValidateBackupFilePath(backupsDir, selectedFile.FullName, out string validZipPath))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] Ошибка безопасности: недопустимый путь к файлу архива.");
            Console.ResetColor();
            return;
        }

        Console.WriteLine($"\nВыбран архив: {selectedFile.Name}");
        Console.WriteLine("  1. ⚙️ Восстановить только конфигурационные файлы (appsettings.json, nodes.json)");
        Console.WriteLine("  2. 🗄️ Восстановить только базу данных document_control.db (с созданием страховочной копии .pre_restore.bak)");
        Console.WriteLine("  3. 🔄 Полное восстановление (БД + конфигурационные файлы)");
        Console.WriteLine("  0. Отмена");
        Console.Write("\nВыберите режим восстановления [0-3]: ");

        var mode = Console.ReadLine()?.Trim();
        if (mode != "1" && mode != "2" && mode != "3")
            return;

        bool restoreConfigs = mode == "1" || mode == "3";
        bool restoreDb = mode == "2" || mode == "3";

        Console.ForegroundColor = ConsoleColor.Yellow;
        Console.Write("Подтвердите выполнение восстановления (текущие данные будут перезаписаны) [y/N]: ");
        Console.ResetColor();
        var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (confirm != "y" && confirm != "д" && confirm != "yes")
        {
            Console.WriteLine("Восстановление отменено.");
            return;
        }

        try
        {
            using var archive = ZipFile.OpenRead(validZipPath);

            if (restoreDb)
            {
                var dbEntry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, "document_control.db", StringComparison.OrdinalIgnoreCase));

                if (dbEntry == null)
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine("[!] В выбранном архиве отсутствует файл document_control.db.");
                    Console.ResetColor();
                }
                else
                {
                    string? dbDir = Path.GetDirectoryName(dbPath);
                    if (!string.IsNullOrEmpty(dbDir) && !Directory.Exists(dbDir))
                        Directory.CreateDirectory(dbDir);

                    // 1. Создание страховочной копии .pre_restore.bak
                    if (File.Exists(dbPath))
                    {
                        string safetyBackupPath = $"{dbPath}.pre_restore.bak";
                        try
                        {
                            if (File.Exists(safetyBackupPath))
                                File.Delete(safetyBackupPath);

                            using (var currentConn = new SqliteConnection($"Data Source={dbPath}"))
                            using (var bakConn = new SqliteConnection($"Data Source={safetyBackupPath}"))
                            {
                                currentConn.Open();
                                bakConn.Open();
                                currentConn.BackupDatabase(bakConn);
                            }
                            SqliteConnection.ClearAllPools();
                        }
                        catch
                        {
                            File.Copy(dbPath, safetyBackupPath, overwrite: true);
                        }

                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine($"[+] Создана страховочная копия текущей БД: {safetyBackupPath}");
                        Console.ResetColor();
                    }

                    // 2. Извлечение снимка во внутренний закрытый temp_backup и восстановление через SQLite Backup API
                    string tempRoot = ResolveTempBackupRoot(dbPath);
                    string tempExtractDb = Path.Combine(tempRoot, $"dcs_restore_{Guid.NewGuid():N}.db");
                    try
                    {
                        dbEntry.ExtractToFile(tempExtractDb, overwrite: true);

                        using (var srcConn = new SqliteConnection($"Data Source={tempExtractDb}"))
                        using (var targetConn = new SqliteConnection($"Data Source={dbPath}"))
                        {
                            srcConn.Open();
                            targetConn.Open();
                            srcConn.BackupDatabase(targetConn);
                        }
                        SqliteConnection.ClearAllPools();

                        if (OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol"))
                            ConsoleUiHelper.TryChownToServiceUser(dbPath);

                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine($"[OK] База данных успешно восстановлена в: {dbPath}");
                        Console.ResetColor();
                    }
                    finally
                    {
                        try
                        {
                            if (File.Exists(tempExtractDb))
                                File.Delete(tempExtractDb);
                        }
                        catch { }
                    }
                }
            }

            if (restoreConfigs)
            {
                var webEntry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, "web_appsettings.json", StringComparison.OrdinalIgnoreCase));
                if (webEntry != null)
                {
                    byte[] webBytes = ReadEntryWithLimit(webEntry, MaxConfigEntryBytes);
                    bool hasTlsSecret = false;
                    try
                    {
                        hasTlsSecret = JsonNode.Parse(webBytes)?["Tls"]?["CertPassword"] is not null;
                    }
                    catch { }

                    if (hasTlsSecret)
                        ConsoleUiHelper.WriteSensitiveFile(webSettingsPath, webBytes);
                    else
                        ConsoleUiHelper.WriteConfigFilePreservingOwnership(webSettingsPath, webBytes);

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[OK] Восстановлен Web appsettings.json: {webSettingsPath}");
                    Console.ResetColor();
                }

                var workerEntry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, "worker_appsettings.json", StringComparison.OrdinalIgnoreCase));
                if (workerEntry != null)
                {
                    byte[] workerBytes = ReadEntryWithLimit(workerEntry, MaxConfigEntryBytes);
                    ConsoleUiHelper.WriteConfigFilePreservingOwnership(workerSettingsPath, workerBytes);
                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine($"[OK] Восстановлен Worker appsettings.json: {workerSettingsPath}");
                    Console.ResetColor();
                }

                var nodesEntry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, "nodes.json", StringComparison.OrdinalIgnoreCase));
                if (nodesEntry != null)
                {
                    byte[] nodesBytes = ReadEntryWithLimit(nodesEntry, MaxConfigEntryBytes);
                    var nodesTargets = VerifierNodesModule.ResolveAllConfiguratorNodesPaths(repoRoot, webSettingsPath, workerSettingsPath);
                    foreach (var nt in nodesTargets)
                    {
                        ConsoleUiHelper.WriteConfigFilePreservingOwnership(nt, nodesBytes);
                    }

                    Console.ForegroundColor = ConsoleColor.Green;
                    Console.WriteLine("[OK] Восстановлен nodes.json для Web и Worker.");
                    Console.ResetColor();
                }

                var keyEntry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.FullName, "dcs_master.key", StringComparison.OrdinalIgnoreCase));
                if (keyEntry != null && mode == "3")
                {
                    Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.Write("\nВ архиве обнаружена резервная копия мастер-ключа dcs_master.key. Восстановить ключ? [y/N]: ");
                    Console.ResetColor();
                    var keyConfirm = Console.ReadLine()?.Trim().ToLowerInvariant();
                    if (keyConfirm == "y" || keyConfirm == "д" || keyConfirm == "yes")
                    {
                        byte[] keyBytes = ReadEntryWithLimit(keyEntry, MaxKeyEntryBytes);
                        string? keyDir = Path.GetDirectoryName(keyPath);
                        if (!string.IsNullOrEmpty(keyDir))
                        {
                            Directory.CreateDirectory(keyDir);
                            if (OperatingSystem.IsLinux() && Directory.Exists("/var/lib/doccontrol"))
                                ConsoleUiHelper.TryChownToServiceUser(keyDir);
                        }

                        ConsoleUiHelper.WriteSensitiveFile(keyPath, keyBytes);

                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine($"[OK] Мастер-ключ dcs_master.key восстановлен с защищёнными правами ОС: {keyPath}");
                        Console.ResetColor();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\n[-] Ошибка восстановления из резервной копии: {ex.Message}");
            Console.ResetColor();
        }
    }

    private static void DeleteBackupsInConsole(string backupsDir)
    {
        var files = GetBackupFiles(backupsDir);
        if (files.Count == 0)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("\n[!] Архивы резервных копий не найдены.");
            Console.ResetColor();
            return;
        }

        ListBackupsInConsole(backupsDir);
        Console.Write($"\nВведите номер архива для удаления [1-{files.Count}] (или 0 для отмены): ");
        if (!int.TryParse(Console.ReadLine()?.Trim(), out int idx) || idx < 1 || idx > files.Count)
            return;

        var selectedFile = files[idx - 1];
        if (!TryValidateBackupFilePath(backupsDir, selectedFile.FullName, out string validZipPath))
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine("[-] Ошибка безопасности: недопустимый путь к файлу архива.");
            Console.ResetColor();
            return;
        }

        Console.Write($"Вы уверены, что хотите удалить архив '{selectedFile.Name}'? [y/N]: ");
        var confirm = Console.ReadLine()?.Trim().ToLowerInvariant();
        if (confirm != "y" && confirm != "д" && confirm != "yes")
            return;

        try
        {
            File.Delete(validZipPath);
            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"[OK] Архив '{selectedFile.Name}' успешно удалён.");
            Console.ResetColor();
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"[-] Ошибка удаления архива: {ex.Message}");
            Console.ResetColor();
        }
    }
}
