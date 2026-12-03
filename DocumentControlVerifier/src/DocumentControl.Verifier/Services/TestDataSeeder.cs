using DocumentControl.Verifier.Data;
using Microsoft.Data.Sqlite;

namespace DocumentControl.Verifier.Services;

/// <summary>
/// Сервис заполнения тестовыми данными базы Verifier в режиме Development.
///
/// ПАСПОРТ КЛАССА:
/// Назначение: При запуске в Development-окружении заполняет PublicVersions
/// реальными данными из производственной БД DCS (Mode A) или встроенным
/// снимком (Mode B, если DCS БД недоступна).
///
/// Алгоритм выбора режима:
/// 1. Проверяет наличие файла DCS БД по пути из конфигурации Database:DcsSourcePath
///    или по умолчанию C:\DocControl\Data\document_control.db.
/// 2. Mode A — читает реальные данные из Packages + Versions DCS через
///    Microsoft.Data.Sqlite. Вычисляет SupersededById.
/// 3. Mode B — использует встроенный снимок из реальной БД (43 записи).
///    Используется когда DCS недоступна (Linux, тестовая среда без DCS).
///
/// РИСКИ И ЗАЩИТЫ:
/// - CWE-23 (Path Traversal): путь к DCS БД берётся из конфигурации.
///   Защита: Path.GetFullPath() нормализует путь; File.Exists() проверяет
///   доступность без выполнения произвольного кода.
/// - CWE-89 (SQL Injection): DCS БД — readonly источник, все запросы
///   содержат только константные строки и типизированные параметры.
/// - Circular SupersededById: Алгоритм вычисления SupersededById гарантированно
///   не создаёт циклических ссылок, т.к. ссылаемся только на СЛЕДУЮЩУЮ
///   версию (с большим SequenceNumber в том же пакете), никогда — на предыдущую.
/// - Идемпотентность: UpsertAsync использует INSERT OR REPLACE.
///   Повторный запуск не дублирует данные.
///
/// УГРОЗЫ:
/// - Если злоумышленник получит write-доступ к DCS БД до запуска сидера,
///   он сможет внедрить вредоносные данные в PublicVersions.
///   Защита: сидер работает ТОЛЬКО в Development. В Production данные
///   поступают исключительно через Sync API с HMAC-валидацией.
///
/// АРХИТЕКТУРА:
/// • Статический класс (нет состояния, нет DI зависимостей кроме параметров).
/// • Вызывается из Program.cs только в Development-окружении после InitializeAsync.
/// • SRP: только заполнение тестовыми данными. Никакой бизнес-логики.
/// </summary>
public static class TestDataSeeder
{
    /// <summary>
    /// Запускает заполнение тестовыми данными.
    /// </summary>
    /// <param name="repository">Репозиторий Verifier для записи данных.</param>
    /// <param name="configuration">Конфигурация приложения.</param>
    /// <param name="logger">Логгер.</param>
    /// <param name="ct">Токен отмены.</param>
    public static async Task SeedAsync(
        IVerificationRepository repository,
        IConfiguration configuration,
        ILogger logger,
        CancellationToken ct = default)
    {
        // Определяем путь к DCS БД
        string dcsDbPath = ResolveDcsDbPath(configuration);

        List<PublicVersion> versions;

        if (File.Exists(dcsDbPath))
        {
            logger.LogInformation("TestDataSeeder: Mode A — reading from DCS database at {Path}", dcsDbPath);
            versions = await ReadFromDcsAsync(dcsDbPath, ct);
        }
        else
        {
            logger.LogWarning(
                "TestDataSeeder: DCS database not found at {Path}. Mode B — using embedded snapshot.",
                dcsDbPath);
            versions = GetEmbeddedSnapshot();
        }

        logger.LogInformation("TestDataSeeder: seeding {Count} versions...", versions.Count);

        foreach (var version in versions)
        {
            await repository.UpsertAsync(version, ct);
        }

        logger.LogInformation("TestDataSeeder: completed successfully.");
    }

    // ================================================================
    // Mode A: Чтение из реальной DCS БД
    // ================================================================

    private static async Task<List<PublicVersion>> ReadFromDcsAsync(string dcsDbPath, CancellationToken ct)
    {
        // Открываем DCS БД в режиме ReadOnly — не изменяем производственные данные!
        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dcsDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        // Шаг 1: читаем все версии с именами пакетов
        var rawVersions = new List<RawDcsVersion>();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);

        // JOIN Versions + Packages. Явно исключаем:
        //   - FolderPath (внутренний путь сервера — конфиденциально)
        //   - ErrorMessage (внутренняя диагностика)
        //   - CreatedBy (персональные данные, Zero-Trust)
        //   - PackageId (внутренний GUID)
        const string sql = """
            SELECT v.Id, p.Name, v.SequenceNumber, v.RawSourceName,
                   v.IsFolder, v.Status, v.PublishedAt, v.ObsoletedAt,
                   v.FileHashSha256, v.FileSizeBytes, v.Note
            FROM Versions v
            JOIN Packages p ON v.PackageId = p.PackageId
            ORDER BY v.Id
            """;

        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            rawVersions.Add(new RawDcsVersion(
                Id: reader.GetInt32(0),
                PackageName: reader.GetString(1),
                SequenceNumber: reader.GetInt32(2),
                RawSourceName: reader.GetString(3),
                IsFolder: reader.GetInt32(4) != 0,
                Status: reader.GetInt32(5),
                PublishedAt: ParseDateTime(reader.GetString(6)),
                ObsoletedAt: reader.IsDBNull(7) ? null : ParseDateTime(reader.GetString(7)),
                FileHashSha256: reader.IsDBNull(8) ? null : reader.GetString(8),
                FileSizeBytes: reader.IsDBNull(9) ? null : reader.GetInt64(9),
                Note: reader.IsDBNull(10) ? null : reader.GetString(10)
            ));
        }

        // Шаг 2: Вычисляем SupersededById
        // Для каждой Obsolete-версии находим следующую версию в том же пакете
        // (с наименьшим SequenceNumber > текущего). Это и есть "замена".
        return ComputeSupersededById(rawVersions);
    }

    // ================================================================
    // Вычисление SupersededById
    // ================================================================

    private static List<PublicVersion> ComputeSupersededById(List<RawDcsVersion> rawVersions)
    {
        // Индекс: PackageName → отсортированный список версий
        var byPackage = rawVersions
            .GroupBy(v => v.PackageName)
            .ToDictionary(g => g.Key, g => g.OrderBy(v => v.SequenceNumber).ToList());

        var now = DateTime.UtcNow;
        var result = new List<PublicVersion>(rawVersions.Count);

        foreach (var raw in rawVersions)
        {
            int? supersededById = null;

            if (raw.Status == 2) // Obsolete
            {
                // Ищем следующую версию в том же пакете с SequenceNumber > текущего
                if (byPackage.TryGetValue(raw.PackageName, out var siblings))
                {
                    var next = siblings.FirstOrDefault(v =>
                        v.SequenceNumber > raw.SequenceNumber &&
                        v.Id != raw.Id); // защита от самоссылки

                    supersededById = next?.Id;
                }
            }

            // Защита от случайной самоссылки (CWE-20)
            if (supersededById == raw.Id)
                supersededById = null;

            result.Add(new PublicVersion
            {
                Id = raw.Id,
                PackageName = Truncate(raw.PackageName, 500),
                SequenceNumber = raw.SequenceNumber,
                RawSourceName = Truncate(raw.RawSourceName, 500),
                IsFolder = raw.IsFolder,
                Status = raw.Status,
                PublishedAt = raw.PublishedAt,
                ObsoletedAt = raw.ObsoletedAt,
                SupersededById = supersededById,
                FileHashSha256 = raw.FileHashSha256,
                FileSizeBytes = raw.FileSizeBytes,
                Note = raw.Note is not null ? Truncate(raw.Note, 500) : null,
                SyncedAt = now
            });
        }

        return result;
    }

    // ================================================================
    // Mode B: Встроенный снимок (реальные данные из DCS на 2026-11-16)
    // ================================================================

    private static List<PublicVersion> GetEmbeddedSnapshot()
    {
        var now = DateTime.UtcNow;

        // Снимок реальных данных из document_control.db на 2026-11-16.
        // 43 записи. SupersededById вычислен заранее по тому же алгоритму.
        // Status: 1=Actual, 2=Obsolete. IsFolder: false для всех (все файлы).
        return
        [
            V(1,  "52", 1, "52-1",             false, 2, "2026-10-23 19:33:58", null, null, null, null, supersededById: 3),
            V(3,  "52", 3, "52-2",             false, 2, "2026-10-26 11:52:15", null, null, null, null, supersededById: 14),
            V(4,  "53", 1, "53-1",             false, 2, "2026-10-26 12:22:50", null, null, null, null, supersededById: 8),
            V(6,  "54", 1, "54-1text.docx",   false, 2, "2026-10-26 16:12:15", null, null, null, null, supersededById: 7),
            V(7,  "54", 2, "54-1text.docx",   false, 1, "2026-10-26 16:12:22", null, null, null, null),
            V(8,  "53", 2, "53-2",             false, 1, "2026-10-26 18:47:29", null, null, null, null),
            V(9,  "55", 1, "55-1",             false, 2, "2026-10-27 08:27:07", null, null, null, null, supersededById: 15),
            V(10, "57", 1, "57-1",             false, 2, "2026-10-28 16:27:29", null, null, null, null, supersededById: 13),
            V(11, "56", 1, "388_21-2-Р-ИС-4.7.3-КЖ3.ВОР_Изм.1.pdf", false, 2, "2026-10-29 08:19:11", null, null, null, null, supersededById: 12),
            V(12, "56", 2, "7_25-01-Р-ИС-3.1.3-КЖ3_Лист 6_Оголовок монолитный ОГм1л.pdf", false, 1, "2026-10-29 08:39:09", null, null, null, null),
            V(13, "57", 2, "7_25-01-Р-ИС-3.1.3-КЖ3_Лист 6_Оголовок монолитный ОГм1л.pdf", false, 2, "2026-10-29 09:18:59", null, null, null, null, supersededById: 21),
            V(14, "52", 4, "7_25-01-Р-ИС-3.1.3-КЖ3_Лист 6_Оголовок монолитный ОГм1л.pdf", false, 1, "2026-10-29 11:04:04", null, null, null, null),
            V(15, "55", 2, "ЗСС_пересдачи.pdf", false, 2, "2026-10-29 12:32:47", null, null, null, null, supersededById: 16),
            V(16, "55", 3, "01_25.07.2024",    false, 1, "2026-10-29 12:46:27", null, null, null, null),
            V(17, "59", 1, "01_25.07.2024",    false, 1, "2026-10-30 07:34:42", null, null, null, null),
            V(18, "60", 1, "01_25.07.2024",    false, 2, "2026-10-30 08:18:30", null, null, null, null, supersededById: 19),
            V(19, "60", 2, "01_25.07.2024 - final_test", false, 2, "2026-10-30 10:55:08", null, null, null, null, supersededById: 20),
            V(20, "60", 3, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 1, "2026-10-30 15:24:27", null, null, null, null),
            V(21, "57", 3, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 2, "2026-10-30 16:05:32", null, null, null, null, supersededById: 25),
            V(22, "61", 1, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 2, "2026-10-30 16:30:54", null, null, null, null, supersededById: 32),
            V(23, "62", 1, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 2, "2026-10-30 17:49:22", null, null, null, null, supersededById: 24),
            V(24, "62", 2, "62-2",             false, 1, "2026-11-02 11:56:05", null, null, null, null),
            V(25, "57", 4, "57-4",             false, 2, "2026-11-02 13:58:27", null, null, null, null, supersededById: 26),
            V(26, "57", 5, "57-5",             false, 2, "2026-11-02 13:58:27", null, null, null, null, supersededById: 27),
            V(27, "57", 6, "2023.09.19 ПК 243+35 БНС 20 (0,5-5,5м) керны.pdf", false, 1, "2026-11-02 13:58:27", null, null, null, null),
            V(28, "63", 1, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 2, "2026-11-03 09:02:29", null, null, null, null, supersededById: 30),
            V(29, "64", 1, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 2, "2026-11-03 09:02:29", null, null, null, null, supersededById: 31),
            V(30, "63", 2, "63-2",             false, 2, "2026-11-03 10:55:33", null, null, null, null, supersededById: 33),
            V(31, "64", 2, "04_28.09.2026_Изм. 1", false, 1, "2026-11-03 13:20:46", null, null, null, null),
            V(32, "61", 2, "12...13_25-01-Р-ИС-3.1.3-КЖ3_Лист 11_Стена облицовочная СОм1л.Опалубка.pdf", false, 1, "2026-11-03 13:41:40", null, null, null, null),
            V(33, "63", 3, "12...13_25-01-Р-ИС-3.1.3-КЖ3_Лист 11_Стена облицовочная СОм1л.Опалубка.pdf", false, 2, "2026-11-03 13:41:41", null, null, null, null, supersededById: 34),
            V(34, "63", 4, "12...13_25-01-Р-ИС-3.1.3-КЖ3_Лист 12_Стена облицовочная СОм1л. Армирование.pdf", false, 2, "2026-11-03 13:41:42", null, null, null, null, supersededById: 35),
            V(35, "63", 5, "63-3",             false, 1, "2026-11-05 10:45:32", null, null, null, null),
            V(36, "65", 1, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 1, "2026-11-05 14:27:12", null, null, null, null),
            V(37, "66", 1, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 2, "2026-11-05 17:32:54", null, null, null, null, supersededById: 39),
            V(38, "67", 1, "388_21-2-Р-ИС-4.4.1_КЖ1.pdf",       false, 1, "2026-11-06 07:14:38", null, null, null, null),
            V(39, "66", 2, "66-2_Опоры КЖ4",  false, 2, "2026-11-09 11:31:38", null, null, null, null, supersededById: 40),
            V(40, "66", 3, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1 — копия.pdf", false, 2, "2026-11-09 12:10:30", null, null, null, null, supersededById: 41),
            V(41, "66", 4, "66-4",             false, 1, "2026-11-09 14:57:22", null, null, null, null),
            V(42, "70", 1, "70-1",             false, 2, "2026-11-09 15:45:15", null, null, null, null, supersededById: 43),
            V(43, "70", 2, "70-1 — копия",    false, 1, "2026-11-09 18:39:06", null, null, null, null),
            V(44, "71", 1, "388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false, 2, "2026-11-11 10:26:59",
                obsoletedAt: "2026-11-11 15:41:49",
                hash: "aa65a4821ecb316231327471fbc545aafc136a5620c1bd3e72efcad2a79ebec6",
                size: 21354990, note: null, supersededById: 45),
            V(45, "71", 2, "С-79-РД-СВСиУ4.14 Оп6С3", false, 1, "2026-11-11 15:41:16",
                null, null, 39343778, null),
        ];

        PublicVersion V(
            int id, string pkg, int seq, string src,
            bool isFolder, int status, string publishedAt,
            string? obsoletedAt, string? hash, long? size, string? note,
            int? supersededById = null) => new()
        {
            Id = id,
            PackageName = pkg,
            SequenceNumber = seq,
            RawSourceName = src,
            IsFolder = isFolder,
            Status = status,
            PublishedAt = DateTime.Parse(publishedAt, null, System.Globalization.DateTimeStyles.AssumeUniversal).ToUniversalTime(),
            ObsoletedAt = obsoletedAt is not null
                ? DateTime.Parse(obsoletedAt, null, System.Globalization.DateTimeStyles.AssumeUniversal).ToUniversalTime()
                : null,
            SupersededById = supersededById,
            FileHashSha256 = hash,
            FileSizeBytes = size,
            Note = note,
            SyncedAt = now
        };
    }

    // ================================================================
    // ================================================================

    private static string ResolveDcsDbPath(IConfiguration configuration)
    {
        string raw = configuration["Database:DcsSourcePath"]
            ?? @"C:\DocControl\Data\document_control.db";

        // Нормализация пути (защита от path traversal в конфиге)
        return Path.GetFullPath(raw);
    }

    private static DateTime ParseDateTime(string value) =>
        DateTime.Parse(value, null, System.Globalization.DateTimeStyles.AssumeUniversal).ToUniversalTime();

    /// <summary>
    /// Обрезает строку до maxLength символов. Защита от слишком длинных значений из DCS.
    /// </summary>
    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

    // ================================================================
    // Internal DTO для Mode A
    // ================================================================

    private sealed record RawDcsVersion(
        int Id,
        string PackageName,
        int SequenceNumber,
        string RawSourceName,
        bool IsFolder,
        int Status,
        DateTime PublishedAt,
        DateTime? ObsoletedAt,
        string? FileHashSha256,
        long? FileSizeBytes,
        string? Note
    );
}
