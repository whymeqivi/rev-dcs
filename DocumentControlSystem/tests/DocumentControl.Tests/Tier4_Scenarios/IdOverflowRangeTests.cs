using System.Net;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Infrastructure.Sync;
using DocumentControl.Tests.Harness;
using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DocumentControl.Tests.Tier4_Scenarios;

/// <summary>
/// Интеграционный тест перехода нумерации версий через 6-значную границу (999910..1000010).
/// Создаёт изолированную тестовую БД верификатора в каталоге tests, передаёт её путь в конфиг,
/// заполняет диапазон 999910..1000010 через ЦУ и проверяет корректность работы ЦУ и верификатора.
/// </summary>
public sealed class IdOverflowRangeTests : IDisposable
{
    private const int StartId = 999_910;
    private const int EndId = 1_000_010;
    private const int CanceledSampleId = 999_950;
    private const int ExpectedCount = EndId - StartId + 1; // 101 запись

    private readonly string _testDataDir;
    private readonly string _verifierDbPath;
    private readonly string _masterDbPath;
    private readonly string _keyPath;

    public IdOverflowRangeTests()
    {
        string testsRoot = ResolveTestsFolder();
        _testDataDir = Path.Combine(testsRoot, "TestData");
        Directory.CreateDirectory(_testDataDir);

        string runSuffix = Guid.NewGuid().ToString("N")[..8];
        _verifierDbPath = Path.Combine(_testDataDir, $"verifier_overflow_999910_1000010_{runSuffix}.db");
        _masterDbPath = Path.Combine(_testDataDir, $"dcs_master_overflow_999910_1000010_{runSuffix}.db");
        _keyPath = Path.Combine(_testDataDir, $"ed25519_overflow_{runSuffix}.key");
    }

    [Fact]
    public async Task IdRange_999910_To_1000010_WorksEndToEnd_InDcsMasterAndVerifier()
    {
        // =========================================================================
        // 1. Инициализация Верификатора с тестовой БД в папке tests через конфиг
        // =========================================================================
        using var factory = new VerifierTestFactory(customDbPath: _verifierDbPath, deleteDbOnDispose: false);
        File.WriteAllText(_keyPath, Convert.ToHexString(factory.PrivateKey.GetEncoded()).ToLowerInvariant());
        KeyPermissionValidator.SetSecureFilePermissions(_keyPath);

        // Прогреваем хост и проверяем, что конфиг действительно указывает на тестовую БД в папке tests
        using var client = factory.CreateClient();
        using var noRedirectClient = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        var verifierConfig = factory.Services.GetRequiredService<IConfiguration>();
        Assert.Equal(_verifierDbPath, verifierConfig["Database:Path"]);
        Assert.True(File.Exists(_verifierDbPath), $"Тестовая БД верификатора должна существовать по пути: {_verifierDbPath}");

        // =========================================================================
        // 2. ЦУ (DCS Master): реальная SQLite БД + автоинкремент через границу 999999 -> 1000000
        // =========================================================================
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_masterDbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=True")
            .Options;

        DocumentPackage package;
        List<DocumentVersion> createdVersions = new(ExpectedCount);

        await using (var db = new AppDbContext(dbOptions))
        {
            await db.Database.EnsureCreatedAsync();

            // Смещаем SQLite AUTOINCREMENT для таблицы Versions на 999909,
            // чтобы первая созданная версия получила Id = 999910, а 91-я — Id = 1000000.
            await db.Database.ExecuteSqlRawAsync("DELETE FROM sqlite_sequence WHERE name = 'Versions';");
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO sqlite_sequence(name, seq) VALUES ('Versions', {0});",
                StartId - 1);

            package = new DocumentPackage("КЖ-OVERFLOW", @"D:\Drawings\OverflowTest");
            db.Packages.Add(package);
            await db.SaveChangesAsync();

            for (int expectedId = StartId; expectedId <= EndId; expectedId++)
            {
                int seq = expectedId - StartId + 1;
                var version = package.CreateNewVersion($"Лист_КЖ_{expectedId}_Изм.{seq}.pdf", isFolder: false);
                version.SetFileArtifacts(
                    hashSha256: $"{expectedId:x8}".PadLeft(64, 'a'),
                    sizeBytes: 1_024_000 + seq,
                    createdBy: "engineer_overflow",
                    note: expectedId == 1_000_000 ? "Первый 7-значный ID" : null);

                await db.SaveChangesAsync();

                Assert.Equal(expectedId, version.Id);
                Assert.Equal(expectedId.ToString(), version.FormattedId);

                string outputName = version.GenerateOutputFolderName(package.Name);
                Assert.StartsWith($"{expectedId}_Ver", outputName);

                package.PromoteVersionToActual(version.Id);
                await db.SaveChangesAsync();

                createdVersions.Add(version);
            }

            // Отзываем одну версию в середине диапазона для проверки статуса Canceled
            package.CancelVersion(CanceledSampleId);
            await db.SaveChangesAsync();
        }

        // Проверяем перечитывание из БД ЦУ на границе 999999 -> 1000000
        await using (var verifyMasterDb = new AppDbContext(dbOptions))
        {
            var dbVersions = await verifyMasterDb.Versions
                .OrderBy(v => v.Id)
                .ToListAsync();

            Assert.Equal(ExpectedCount, dbVersions.Count);
            Assert.Equal(StartId, dbVersions.First().Id);
            Assert.Equal(EndId, dbVersions.Last().Id);

            var v999999 = dbVersions.Single(v => v.Id == 999_999);
            var v1000000 = dbVersions.Single(v => v.Id == 1_000_000);
            var v1000010 = dbVersions.Single(v => v.Id == 1_000_010);
            var vCanceled = dbVersions.Single(v => v.Id == CanceledSampleId);

            Assert.Equal("999999", v999999.FormattedId);
            Assert.Equal(VersionStatus.Obsolete, v999999.Status);

            Assert.Equal("1000000", v1000000.FormattedId);
            Assert.Equal(VersionStatus.Obsolete, v1000000.Status);

            Assert.Equal("1000010", v1000010.FormattedId);
            Assert.Equal(VersionStatus.Actual, v1000010.Status);

            Assert.Equal(VersionStatus.Canceled, vCanceled.Status);

            // Проверяем SyncOutboxService ЦУ с 7-значным ID
            var masterConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Path"] = _masterDbPath })
                .Build();
            var realOutbox = new SyncOutboxService(masterConfig, NullLogger<SyncOutboxService>.Instance);
            await realOutbox.EnsureTableAsync();

            var syncItemBoundary = new SyncVersionItem(
                id: v1000000.Id,
                packageName: package.Name,
                sequenceNumber: v1000000.SequenceNumber,
                rawSourceName: v1000000.RawSourceName,
                isFolder: v1000000.IsFolder,
                status: (int)v1000000.Status,
                publishedAt: v1000000.PublishedAt,
                obsoletedAt: v1000000.ObsoletedAt,
                supersededById: EndId,
                fileHashSha256: v1000000.FileHashSha256,
                fileSizeBytes: v1000000.FileSizeBytes,
                note: v1000000.Note);

            Assert.Equal("КЖ-OVERFLOW/1000000", syncItemBoundary.DrawingId);
            await realOutbox.EnqueueAsync("edge-overflow-node", new[] { syncItemBoundary });
            var pending = await realOutbox.GetPendingAsync(10);
            Assert.Single(pending);
            Assert.Contains("1000000", pending[0].PayloadJson);
        }

        // =========================================================================
        // 3. Подписанная Ed25519 синхронизация всех 101 версий (999910..1000010) из ЦУ в Верификатор
        // =========================================================================
        var keyProvider = new Ed25519KeyProvider(_keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var nodeOptions = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new()
                {
                    Id = "edge-overflow-node",
                    BaseUrl = "http://localhost",
                    RouteToken = factory.RouteToken,
                    IsEnabled = true
                }
            }
        };

        var outboxMessages = createdVersions
            .Select((v, idx) => new SyncOutboxMessage
            {
                Id = idx + 1,
                VersionId = v.Id,
                EventType = (int)v.Status,
                Status = SyncOutboxStatus.Pending
            })
            .ToList();

        var packageNames = new Dictionary<Guid, string> { [package.PackageId] = package.Name };

        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(nodeOptions),
            _ => factory.CreateClient(),
            outboxMessages,
            createdVersions,
            packageNames);

        int syncedCount = await worker.ProcessBatchAsync();
        Assert.Equal(ExpectedCount, syncedCount);
        Assert.All(outboxMessages, msg => Assert.Equal(SyncOutboxStatus.Completed, msg.Status));

        // =========================================================================
        // 4. Проверка репозитория Верификатора и HTTP-проверки актуальности (999910..1000010)
        // =========================================================================
        using (var scope = factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();

            for (int id = StartId; id <= EndId; id++)
            {
                Assert.True(DrawingIdParser.TryParse(id.ToString(), out int parsedId));
                Assert.Equal(id, parsedId);
                Assert.Equal(id.ToString(), DrawingIdParser.FormattedId(id));

                var entity = await repo.GetByIdAsync(id);
                Assert.NotNull(entity);
                Assert.Equal(id, entity.Id);
                Assert.Equal(id.ToString(), entity.FormattedId);

                if (id == EndId)
                {
                    Assert.True(entity.IsActual);
                    Assert.Null(entity.SupersededById);
                }
                else if (id == CanceledSampleId)
                {
                    Assert.True(entity.IsCanceled);
                }
                else
                {
                    Assert.False(entity.IsActual);
                    Assert.Equal(id + 1, entity.SupersededById);
                }
            }
        }

        // Проверяем реальный HTTP GET /v/{id} для КАЖДОГО ID в диапазоне 999910..1000010
        for (int id = StartId; id <= EndId; id++)
        {
            var resp = await client.GetAsync($"/v/{id}");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

            string rawHtml = await resp.Content.ReadAsStringAsync();
            string html = WebUtility.HtmlDecode(rawHtml);
            Assert.Contains($"Версия {id}", html);
            Assert.DoesNotContain($"#{id}", html);

            if (id == EndId)
            {
                Assert.Contains("banner--actual", rawHtml);
                Assert.Contains("АКТУАЛЬНА / ACTUAL", html);
            }
            else if (id == CanceledSampleId)
            {
                Assert.Contains("banner--canceled", rawHtml);
                Assert.Contains("ОТОЗВАНА / REVOKED", html);
            }
            else
            {
                Assert.Contains("banner--obsolete", rawHtml);
                Assert.Contains("УСТАРЕЛА / OUTDATED", html);
                int nextId = id + 1;
                Assert.Contains($"/v/{nextId}", rawHtml);
            }
        }

        // Проверяем короткие редиректы /{id} -> /v/{id} на границах 6 и 7 знаков
        foreach (int id in new[] { StartId, 999_999, 1_000_000, EndId })
        {
            var redirectResp = await noRedirectClient.GetAsync($"/{id}");
            Assert.Equal(HttpStatusCode.Redirect, redirectResp.StatusCode);
            Assert.Equal($"/v/{id}", redirectResp.Headers.Location?.ToString());
        }

        // Проверяем форму ручного ввода на главной странице (POST /) с 6- и 7-значными номерами
        foreach (var (rawInput, expectedTarget) in new[]
        {
            ("999999", "/v/999999"),
            ("1000000", "/v/1000000"),
            ("#1000000", "/v/1000000"),
            ("1000010", "/v/1000010")
        })
        {
            var postResp = await noRedirectClient.PostAsync(
                "/",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["drawingId"] = rawInput
                }));
            Assert.Equal(HttpStatusCode.Redirect, postResp.StatusCode);
            Assert.Equal(expectedTarget, postResp.Headers.Location?.ToString());
        }

        // Проверяем корректную обработку отсутствующих соседних номеров (без падений 500)
        foreach (int missingId in new[] { StartId - 1, EndId + 1 })
        {
            var missingResp = await client.GetAsync($"/v/{missingId}");
            Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);
            string missingHtml = WebUtility.HtmlDecode(await missingResp.Content.ReadAsStringAsync());
            Assert.Contains("Версия не найдена", missingHtml);
            Assert.Contains(missingId.ToString(), missingHtml);
        }
    }

    private static string ResolveTestsFolder()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DocumentControl.Tests.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }

        return Path.Combine(AppContext.BaseDirectory, "tests");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();

        foreach (string basePath in new[] { _verifierDbPath, _masterDbPath })
        {
            foreach (string file in new[] { basePath, basePath + "-wal", basePath + "-shm" })
            {
                try
                {
                    if (File.Exists(file))
                        File.Delete(file);
                }
                catch { }
            }
        }

        try
        {
            if (File.Exists(_keyPath))
                File.Delete(_keyPath);
        }
        catch { }

        try
        {
            if (Directory.Exists(_testDataDir) && !Directory.EnumerateFileSystemEntries(_testDataDir).Any())
                Directory.Delete(_testDataDir);
        }
        catch { }
    }
}
