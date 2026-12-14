#if DEBUG
using DocumentControl.Verifier.Data;
using Microsoft.Data.Sqlite;

namespace DocumentControl.Verifier.Services;

/// <summary>
/// Сервис заполнения тестовыми данными базы Verifier в режиме Debug/Development.
///
/// ПАСПОРТ КЛАССА:
/// Назначение: При запуске в Development-окружении (только в DEBUG-сборке) заполняет
/// PublicVersions данными из локальной БД DCS (Mode A) или синтетическим набором
/// демонстрационных записей (Mode B, если DCS БД недоступна).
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
                "TestDataSeeder: DCS database not found at {Path}. Mode B — using synthetic demo snapshot.",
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
    // Mode A: Чтение из локальной DCS БД
    // ================================================================

    private static async Task<List<PublicVersion>> ReadFromDcsAsync(string dcsDbPath, CancellationToken ct)
    {
        string connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dcsDbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        var rawVersions = new List<RawDcsVersion>();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);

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

        return ComputeSupersededById(rawVersions);
    }

    // ================================================================
    // Вычисление SupersededById
    // ================================================================

    private static List<PublicVersion> ComputeSupersededById(List<RawDcsVersion> rawVersions)
    {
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
                if (byPackage.TryGetValue(raw.PackageName, out var siblings))
                {
                    var next = siblings.FirstOrDefault(v =>
                        v.SequenceNumber > raw.SequenceNumber &&
                        v.Id != raw.Id);

                    supersededById = next?.Id;
                }
            }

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
    // Mode B: Синтетический демонстрационный снимок (Debug only)
    // ================================================================

    private static List<PublicVersion> GetEmbeddedSnapshot()
    {
        var now = DateTime.UtcNow;

        return
        [
            V(1, "DEMO-PKG-01", 1, "DEMO-01-АР_Лист_1.pdf", false, 2, "2026-01-10 09:00:00",
                obsoletedAt: "2026-01-12 10:00:00",
                hash: "1111111111111111111111111111111111111111111111111111111111111111",
                size: 1024000, note: "Демонстрационная устаревшая ревизия", supersededById: 2),
            V(2, "DEMO-PKG-01", 2, "DEMO-01-АР_Лист_1_Изм1.pdf", false, 1, "2026-01-12 10:00:00",
                obsoletedAt: null,
                hash: "2222222222222222222222222222222222222222222222222222222222222222",
                size: 1048576, note: "Демонстрационная актуальная ревизия"),
            V(3, "DEMO-PKG-02", 1, "DEMO-02-КЖ_Лист_1.pdf", false, 1, "2026-01-15 11:30:00",
                obsoletedAt: null,
                hash: "3333333333333333333333333333333333333333333333333333333333333333",
                size: 2097152, note: null),
            V(4, "DEMO-PKG-03", 1, "DEMO-03-ОВ_Комплект", true, 4, "2026-01-20 14:00:00",
                obsoletedAt: "2026-01-22 16:00:00",
                hash: null,
                size: null, note: "Демонстрационная аннулированная версия")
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

    private static string ResolveDcsDbPath(IConfiguration configuration)
    {
        string raw = configuration["Database:DcsSourcePath"]
            ?? @"C:\DocControl\Data\document_control.db";

        return Path.GetFullPath(raw);
    }

    private static DateTime ParseDateTime(string value) =>
        DateTime.Parse(value, null, System.Globalization.DateTimeStyles.AssumeUniversal).ToUniversalTime();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength];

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
#endif
