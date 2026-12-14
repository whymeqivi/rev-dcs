using System.Collections.Concurrent;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using DocumentControl.Application.Common;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Services;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Infrastructure.Sync;
using DocumentControl.Tests.Harness;
using DocumentControl.Worker.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

/// <summary>
/// Тесты Фазы 1:
/// - A-7: PRAGMA (busy_timeout=5000, synchronous=NORMAL, foreign_keys=ON) на каждом соединении EF Core и ADO.NET;
/// - A-3: Идемпотентная миграция SyncOutbox (NextRetryAt + индекс) и однократный lazy-init UserAuthService;
/// - A-4: Атомарный Transactional Outbox в VersionService и VersionProcessorStandaloneService;
/// - A-1, A-2: Экспоненциальный backoff, отсутствие spin-loop, параллельная доставка по нодам с порядком внутри ноды,
///             пакетная обработка готовых версий мимо InQueue и заблокированных файлов;
/// - A-9: Автоочистка SyncOutbox батчами по 1000 строк в CleanupService.
/// </summary>
public sealed class Phase1PersistenceAndOutboxTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase1PersistenceAndOutboxTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dcs_phase1_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "phase1_test.db");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private IConfiguration BuildTestConfig()
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = _dbPath,
                ["UserActionsLog:IsEnabled"] = "false",
                ["Security:AllowedRoots:0"] = _tempDir,
                ["Storage:SourceRoot"] = _tempDir,
                ["Storage:OutputRoot"] = Path.Combine(_tempDir, "_Output"),
                ["FileMonitor:WatchPath"] = _tempDir
            })
            .Build();
    }

    private AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteConnectionHelper.BuildConnectionString(_dbPath))
            .AddInterceptors(new SqlitePragmaConnectionInterceptor())
            .Options;
        return new AppDbContext(options);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // A-7: PRAGMA на каждом подключении EF Core и ADO.NET
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task AddInfrastructure_AppliesRequiredSqlitePragmas_OnEveryConnection()
    {
        var config = BuildTestConfig();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(config);
        services.AddInfrastructure(config, _dbPath);

        using var provider = services.BuildServiceProvider();
        await provider.InitializeInfrastructureAsync();

        // Останавливаем FileSystemMonitorService, запущенный при инициализации
        provider.GetRequiredService<DocumentControl.Infrastructure.FileSystem.FileSystemMonitorService>().Dispose();

        // Очищаем пул и открываем свежее физическое соединение через EF Core,
        // чтобы гарантированно проверить работу SqlitePragmaConnectionInterceptor
        SqliteConnection.ClearAllPools();

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.OpenConnectionAsync();
        var conn = db.Database.GetDbConnection();

        Assert.Equal(5000L, await ExecuteScalarLongAsync(conn, "PRAGMA busy_timeout;"));
        Assert.Equal(1L, await ExecuteScalarLongAsync(conn, "PRAGMA synchronous;")); // NORMAL = 1
        Assert.Equal(1L, await ExecuteScalarLongAsync(conn, "PRAGMA foreign_keys;")); // ON = 1
    }

    [Fact]
    public async Task SqliteConnectionHelper_OpenConfiguredSqliteConnectionAsync_AppliesRequiredPragmas()
    {
        string cs = SqliteConnectionHelper.BuildConnectionString(_dbPath);
        await using var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(cs);

        Assert.Equal(5000L, await ExecuteScalarLongAsync(conn, "PRAGMA busy_timeout;"));
        Assert.Equal(1L, await ExecuteScalarLongAsync(conn, "PRAGMA synchronous;"));
        Assert.Equal(1L, await ExecuteScalarLongAsync(conn, "PRAGMA foreign_keys;"));
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // A-3: Идемпотентная миграция SyncOutbox и lazy-init UserAuthService
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task SyncOutboxService_EnsureTableAsync_MigratesLegacyTableWithoutNextRetryAt()
    {
        string cs = SqliteConnectionHelper.BuildConnectionString(_dbPath);
        await using (var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(cs))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE SyncOutbox (
                    Id            INTEGER PRIMARY KEY AUTOINCREMENT,
                    NodeId        TEXT    NOT NULL,
                    PayloadJson   TEXT    NOT NULL,
                    Status        INTEGER NOT NULL DEFAULT 0,
                    AttemptCount  INTEGER NOT NULL DEFAULT 0,
                    CreatedAt     TEXT    NOT NULL,
                    LastAttemptAt TEXT,
                    LastError     TEXT
                );
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var outbox = new SyncOutboxService(BuildTestConfig(), NullLogger<SyncOutboxService>.Instance);
        await outbox.EnsureTableAsync();
        // Повторный вызов полностью идемпотентен
        await outbox.EnsureTableAsync();

        await using (var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(cs))
        {
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var colCmd = conn.CreateCommand())
            {
                colCmd.CommandText = "PRAGMA table_info(SyncOutbox);";
                await using var reader = await colCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    columns.Add(reader.GetString(1));
            }
            Assert.Contains("NextRetryAt", columns);

            var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var idxCmd = conn.CreateCommand())
            {
                idxCmd.CommandText = "PRAGMA index_list(SyncOutbox);";
                await using var reader = await idxCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    indexes.Add(reader.GetString(1));
            }
            Assert.Contains("IX_SyncOutbox_Status_NodeId_NextRetryAt", indexes);
        }
    }

    [Fact]
    public async Task UserAuthService_WorksWithoutExplicitEnsureSeeded_AndLazyInitsOnce()
    {
        var authService = new UserAuthService(BuildTestConfig(), NullLogger<UserAuthService>.Instance);

        // Вызов runtime-метода напрямую (как в старых unit-тестах без хоста) не должен падать
        var admin = await authService.GetUserByUsernameAsync("admin");
        Assert.NotNull(admin);
        Assert.Equal("admin", admin!.Username);

        var fetchedById = await authService.GetUserByIdAsync(admin.Id);
        Assert.NotNull(fetchedById);
        Assert.Equal(admin.Id, fetchedById!.Id);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // A-4: Атомарный Transactional Outbox
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task VersionService_CancelAndNoteUpdate_RollBackAtomically_WhenOutboxEnqueueFails()
    {
        await using (var setupDb = CreateDbContext())
        {
            await setupDb.Database.EnsureCreatedAsync();
            var pkg = new DocumentPackage("АТ-100", Path.Combine(_tempDir, "AT100"));
            pkg.MarkAsRegistered();
            var ver = pkg.CreateNewVersion("sheet1.pdf", isFolder: false);
            setupDb.Packages.Add(pkg);
            await setupDb.SaveChangesAsync();
            pkg.PromoteVersionToActual(ver.Id);
            await setupDb.SaveChangesAsync();
        }

        var nodesMonitor = new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions
        {
            VerifierNodes =
            [
                new VerifierNodeConfig
                {
                    Id = "node-1",
                    Name = "Node 1",
                    BaseUrl = "http://127.0.0.1:5100",
                    RouteToken = "tok-1",
                    IsEnabled = true
                }
            ]
        });

        var failingOutbox = new FailingOutboxService();
        var validator = new PathValidatorService(new TestOptionsMonitor<SecurityOptions>(new SecurityOptions { AllowedRoots = [_tempDir] }));

        await using (var db = CreateDbContext())
        {
            var version = await db.Versions.FirstAsync();
            var svc = new VersionService(
                db,
                validator,
                new TestOptionsMonitor<StorageOptions>(new StorageOptions { SourceRoot = _tempDir, OutputRoot = Path.Combine(_tempDir, "_Output") }),
                new TestOptionsMonitor<WorkerOptions>(new WorkerOptions()),
                NullLogger<VersionService>.Instance,
                failingOutbox,
                nodesMonitor);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc.UpdateVersionNoteAsync(version.Id, "Должно откатиться"));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                svc.CancelVersionAsync(version.Id, "Отзыв тоже должен откатиться"));
        }

        // Проверяем в новом DbContext: ни заметка, ни статус Canceled, ни SyncOutbox не сохранились
        await using (var verifyDb = CreateDbContext())
        {
            var persisted = await verifyDb.Versions.AsNoTracking().FirstAsync();
            Assert.Equal(VersionStatus.Actual, persisted.Status);
            Assert.Null(persisted.Note);
            Assert.Equal(0, await verifyDb.SyncOutbox.CountAsync());
        }
    }

    [Fact]
    public async Task VersionProcessorStandaloneService_RollsBackPromotion_WhenOutboxFails_AndCommitsTogetherOnSuccess()
    {
        string pkgDir = Path.Combine(_tempDir, "PkgAtomic");
        Directory.CreateDirectory(pkgDir);
        string pdf1 = Path.Combine(pkgDir, "v1.pdf");
        string pdf2 = Path.Combine(pkgDir, "v2.pdf");
        await File.WriteAllTextAsync(pdf1, "%PDF-1.4\n1");
        await File.WriteAllTextAsync(pdf2, "%PDF-1.4\n2");

        int v1Id;
        int v2Id;
        await using (var setupDb = CreateDbContext())
        {
            await setupDb.Database.EnsureCreatedAsync();
            var pkg = new DocumentPackage("PkgAtomic", pkgDir);
            pkg.MarkAsRegistered();
            var v1 = pkg.CreateNewVersion("v1.pdf", isFolder: false);
            setupDb.Packages.Add(pkg);
            await setupDb.SaveChangesAsync();
            v1Id = v1.Id;
        }

        var nodesMonitor = new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions
        {
            VerifierNodes =
            [
                new VerifierNodeConfig
                {
                    Id = "node-1",
                    Name = "Node 1",
                    BaseUrl = "http://127.0.0.1:5100",
                    RouteToken = "tok-1",
                    IsEnabled = true
                }
            ]
        });

        // 1. Падающий Outbox -> версия НЕ должна остаться Actual
        var servicesFail = new ServiceCollection();
        servicesFail.AddScoped<IApplicationDbContext>(_ => CreateDbContext());
        using (var spFail = servicesFail.BuildServiceProvider())
        {
            var processorFail = new VersionProcessorStandaloneService(
                spFail.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<VersionProcessorStandaloneService>.Instance,
                new TestOptionsMonitor<WorkerOptions>(new WorkerOptions()),
                new CopyStampService(),
                new StubOutputStorageService(Path.Combine(_tempDir, "_Output")),
                new FailingOutboxService(),
                nodesMonitor);

            await processorFail.ProcessReadyVersionsBatchAsync(CancellationToken.None);
        }

        await using (var checkDb1 = CreateDbContext())
        {
            var v1 = await checkDb1.Versions.AsNoTracking().FirstAsync(v => v.Id == v1Id);
            Assert.Equal(VersionStatus.Error, v1.Status);
            Assert.Equal(0, await checkDb1.SyncOutbox.CountAsync());
        }

        // 2. Рабочий Outbox -> версия Actual и SyncOutbox заполнена в одной транзакции
        await using (var addV2Db = CreateDbContext())
        {
            var pkg = await addV2Db.Packages.Include(p => p.Versions).FirstAsync();
            var v2 = pkg.CreateNewVersion("v2.pdf", isFolder: false);
            await addV2Db.SaveChangesAsync();
            v2Id = v2.Id;
        }

        var realOutbox = new SyncOutboxService(BuildTestConfig(), NullLogger<SyncOutboxService>.Instance);
        var servicesOk = new ServiceCollection();
        servicesOk.AddScoped<IApplicationDbContext>(_ => CreateDbContext());
        using (var spOk = servicesOk.BuildServiceProvider())
        {
            var processorOk = new VersionProcessorStandaloneService(
                spOk.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<VersionProcessorStandaloneService>.Instance,
                new TestOptionsMonitor<WorkerOptions>(new WorkerOptions()),
                new CopyStampService(),
                new StubOutputStorageService(Path.Combine(_tempDir, "_Output")),
                realOutbox,
                nodesMonitor);

            await processorOk.ProcessReadyVersionsBatchAsync(CancellationToken.None);
        }

        await using (var checkDb2 = CreateDbContext())
        {
            var v2 = await checkDb2.Versions.AsNoTracking().FirstAsync(v => v.Id == v2Id);
            Assert.Equal(VersionStatus.Actual, v2.Status);
            var outboxRows = await checkDb2.SyncOutbox.AsNoTracking().ToListAsync();
            Assert.Single(outboxRows);
            Assert.Equal("node-1", outboxRows[0].NodeId);
            Assert.Equal(OutboxEntryStatus.Pending, outboxRows[0].Status);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // A-1 & A-2: Backoff, Spin-loop, Фильтр нод, Параллелизм по нодам, Batch версий
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task SyncOutboxService_RecordFailureAsync_AppliesExponentialBackoff_AndFiltersDisabledNodes()
    {
        var outbox = new SyncOutboxService(BuildTestConfig(), NullLogger<SyncOutboxService>.Instance);
        await outbox.EnsureTableAsync();

        var item = new SyncVersionItem(1, "Pkg/000001", 1, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await outbox.EnqueueAsync("node-enabled", new[] { item });
        await outbox.EnqueueAsync("node-disabled", new[] { item });

        // Фильтрация отключённых нод и пустого списка
        Assert.Empty(await outbox.GetPendingAsync(Array.Empty<string>(), DateTime.UtcNow));

        var enabledOnly = await outbox.GetPendingAsync(new[] { "node-enabled" }, DateTime.UtcNow);
        var enabledEntry = Assert.Single(enabledOnly);
        Assert.Equal("node-enabled", enabledEntry.NodeId);

        // Проверяем последовательность backoff: +2s, +10s, +30s, +120s, +600s
        int[] expectedSeconds = [2, 10, 30, 120, 600];
        for (int attempt = 1; attempt <= 5; attempt++)
        {
            DateTime before = DateTime.UtcNow;
            await outbox.RecordFailureAsync(enabledEntry.Id, $"err-{attempt}", maxRetries: 6);

            await using var db = CreateDbContext();
            var row = await db.SyncOutbox.AsNoTracking().FirstAsync(e => e.Id == enabledEntry.Id);
            Assert.Equal(OutboxEntryStatus.Pending, row.Status);
            Assert.Equal(attempt, row.AttemptCount);
            Assert.NotNull(row.NextRetryAt);

            double actualDelay = (row.NextRetryAt!.Value - before).TotalSeconds;
            Assert.InRange(actualDelay, expectedSeconds[attempt - 1] - 2.0, expectedSeconds[attempt - 1] + 5.0);

            // Пока NextRetryAt в будущем — GetPendingAsync не возвращает запись (устранение spin-loop)
            Assert.Empty(await outbox.GetPendingAsync(new[] { "node-enabled" }, before));
        }

        // 6-я попытка при maxRetries = 6 -> Status = Failed (2), NextRetryAt = null
        await outbox.RecordFailureAsync(enabledEntry.Id, "err-final", maxRetries: 6);
        await using (var db = CreateDbContext())
        {
            var row = await db.SyncOutbox.AsNoTracking().FirstAsync(e => e.Id == enabledEntry.Id);
            Assert.Equal(OutboxEntryStatus.Failed, row.Status);
            Assert.Equal(6, row.AttemptCount);
            Assert.Null(row.NextRetryAt);
        }
    }

    [Fact]
    public async Task SyncOutboxWorker_DispatchesDifferentNodesInParallel_AndPreservesPerNodeOrder()
    {
        var outbox = new SyncOutboxService(BuildTestConfig(), NullLogger<SyncOutboxService>.Instance);
        await outbox.EnsureTableAsync();

        // Порядок в БД: сначала slow-1, fast-1, slow-2, fast-2
        await outbox.EnqueueAsync("slow-node", new[] { new SyncVersionItem(1, "P/000001", 1, 1700000001) });
        await outbox.EnqueueAsync("fast-node", new[] { new SyncVersionItem(2, "P/000002", 1, 1700000002) });
        await outbox.EnqueueAsync("slow-node", new[] { new SyncVersionItem(3, "P/000003", 1, 1700000003) });
        await outbox.EnqueueAsync("fast-node", new[] { new SyncVersionItem(4, "P/000004", 1, 1700000004) });

        var nodesMonitor = new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions
        {
            VerifierNodes =
            [
                new VerifierNodeConfig { Id = "slow-node", BaseUrl = "http://slow.local", RouteToken = "s", IsEnabled = true },
                new VerifierNodeConfig { Id = "fast-node", BaseUrl = "http://fast.local", RouteToken = "f", IsEnabled = true }
            ]
        });

        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastOrder = new ConcurrentQueue<int>();
        var slowOrder = new ConcurrentQueue<int>();

        var syncClient = new DelegatingSyncClient(async (baseUrl, items, ct) =>
        {
            if (baseUrl.Contains("slow.local", StringComparison.Ordinal))
            {
                slowStarted.TrySetResult();
                await slowGate.Task.WaitAsync(ct);
                slowOrder.Enqueue(items[0].Id);
                return new SyncDispatchResult(true);
            }

            fastOrder.Enqueue(items[0].Id);
            return new SyncDispatchResult(true);
        });

        var worker = new SyncOutboxWorker(
            outbox,
            syncClient,
            nodesMonitor,
            NullLogger<SyncOutboxWorker>.Instance);

        var dispatchTask = worker.DispatchBatchOnceAsync(CancellationToken.None);

        // Ждём, пока slow-node заблокируется; за это время fast-node обязан полностью завершиться параллельно
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (fastOrder.Count < 2 && DateTime.UtcNow < deadline)
            await Task.Delay(15);

        Assert.Equal(new[] { 2, 4 }, fastOrder.ToArray());

        // Разблокируем slow-node и проверяем строгий порядок внутри slow-node
        slowGate.SetResult();
        var (fetched, dispatched) = await dispatchTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(4, fetched);
        Assert.Equal(4, dispatched);
        Assert.Equal(new[] { 1, 3 }, slowOrder.ToArray());
    }

    [Fact]
    public async Task SyncOutboxWorker_IsolatedNodeFailure_DoesNotBlockOtherNodes_AndStopsSpinningOnZeroDispatched()
    {
        var outbox = new SyncOutboxService(BuildTestConfig(), NullLogger<SyncOutboxService>.Instance);
        await outbox.EnsureTableAsync();

        await outbox.EnqueueAsync("failing-node", new[] { new SyncVersionItem(10, "P/000010", 1, 1700000010) });
        await outbox.EnqueueAsync("failing-node", new[] { new SyncVersionItem(11, "P/000011", 1, 1700000011) });
        await outbox.EnqueueAsync("healthy-node", new[] { new SyncVersionItem(12, "P/000012", 1, 1700000012) });

        var nodesMonitor = new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions
        {
            VerifierNodes =
            [
                new VerifierNodeConfig { Id = "failing-node", BaseUrl = "http://fail.local", RouteToken = "f", IsEnabled = true },
                new VerifierNodeConfig { Id = "healthy-node", BaseUrl = "http://ok.local", RouteToken = "o", IsEnabled = true }
            ]
        });

        var sentIds = new ConcurrentQueue<int>();
        bool failNodeRecovers = false;
        var syncClient = new DelegatingSyncClient((baseUrl, items, _) =>
        {
            if (baseUrl.Contains("fail.local", StringComparison.Ordinal) && !failNodeRecovers)
                return Task.FromResult(new SyncDispatchResult(false, "503 Unavailable"));

            sentIds.Enqueue(items[0].Id);
            return Task.FromResult(new SyncDispatchResult(true));
        });

        var worker = new SyncOutboxWorker(
            outbox,
            syncClient,
            nodesMonitor,
            NullLogger<SyncOutboxWorker>.Instance);

        var (fetched1, dispatched1) = await worker.DispatchBatchOnceAsync(CancellationToken.None);
        Assert.Equal(3, fetched1);
        // Только healthy-node доставлен; вторая запись failing-node не пошла в обход первой!
        Assert.Equal(1, dispatched1);
        Assert.Equal(new[] { 12 }, sentIds.ToArray());

        // Проверяем запись 10 в failing-node: AttemptCount=1 и NextRetryAt в будущем
        await using (var db = CreateDbContext())
        {
            var rows = await db.SyncOutbox.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
            Assert.Equal(1, rows[0].AttemptCount);
            Assert.NotNull(rows[0].NextRetryAt);
            Assert.Equal(0, rows[1].AttemptCount); // Не пытались отправить out-of-order
            Assert.Equal(OutboxEntryStatus.Sent, rows[2].Status);
        }

        // Даже если failing-node мгновенно ожила, пока запись 10 в backoff,
        // запись 11 НЕ должна уйти в обход 10 — цикл обязан вернуть (0, 0) без spin-loop
        failNodeRecovers = true;
        var (fetched2, dispatched2) = await worker.DispatchBatchOnceAsync(CancellationToken.None);
        Assert.Equal(0, fetched2);
        Assert.Equal(0, dispatched2);
        Assert.Equal(new[] { 12 }, sentIds.ToArray());

        // После истечения backoff (now + 5s) обе записи failing-node возвращаются строго в порядке FIFO [10, 11]
        var dueAfterBackoff = await outbox.GetPendingAsync(new[] { "failing-node" }, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(2, dueAfterBackoff.Count);
        Assert.Equal(1, dueAfterBackoff[0].Id);
        Assert.Equal(2, dueAfterBackoff[1].Id);
    }

    [Fact]
    public async Task VersionProcessorStandaloneService_SkipsInQueueAndLockedFiles_ProcessesReadyBatch()
    {
        string pkgQueueDir = Path.Combine(_tempDir, "PkgInQueue");
        string pkgLockedDir = Path.Combine(_tempDir, "PkgLocked");
        string pkgReadyDir = Path.Combine(_tempDir, "PkgReady");
        Directory.CreateDirectory(pkgQueueDir);
        Directory.CreateDirectory(pkgLockedDir);
        Directory.CreateDirectory(pkgReadyDir);

        await File.WriteAllTextAsync(Path.Combine(pkgQueueDir, "q1.pdf"), "%PDF-1.4\nq1");
        string lockedPdf = Path.Combine(pkgLockedDir, "locked.pdf");
        await File.WriteAllTextAsync(lockedPdf, "%PDF-1.4\nlocked");
        await File.WriteAllTextAsync(Path.Combine(pkgReadyDir, "ready.pdf"), "%PDF-1.4\nready");

        int qVerId, lockedVerId, readyVerId;
        await using (var db = CreateDbContext())
        {
            await db.Database.EnsureCreatedAsync();

            var pkgQueue = new DocumentPackage("PkgInQueue", pkgQueueDir);
            var qVer = pkgQueue.CreateNewVersion("q1.pdf", isFolder: false);
            pkgQueue.MarkAsFailed("simulated queue retry");
            pkgQueue.ResetForRetry(); // возвращает комплект в PackageStatus.InQueue при наличии Processing-версии

            var pkgLocked = new DocumentPackage("PkgLocked", pkgLockedDir);
            pkgLocked.MarkAsRegistered();
            var lVer = pkgLocked.CreateNewVersion("locked.pdf", isFolder: false);

            var pkgReady = new DocumentPackage("PkgReady", pkgReadyDir);
            pkgReady.MarkAsRegistered();
            var rVer = pkgReady.CreateNewVersion("ready.pdf", isFolder: false);

            db.Packages.AddRange(pkgQueue, pkgLocked, pkgReady);
            await db.SaveChangesAsync();

            qVerId = qVer.Id;
            lockedVerId = lVer.Id;
            readyVerId = rVer.Id;
        }

        // Удерживаем эксклюзивную блокировку на locked.pdf
        using var fileLock = new FileStream(lockedPdf, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var services = new ServiceCollection();
        services.AddScoped<IApplicationDbContext>(_ => CreateDbContext());
        using var sp = services.BuildServiceProvider();

        var processor = new VersionProcessorStandaloneService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<VersionProcessorStandaloneService>.Instance,
            new TestOptionsMonitor<WorkerOptions>(new WorkerOptions()),
            new CopyStampService(),
            new StubOutputStorageService(Path.Combine(_tempDir, "_Output")),
            new SyncOutboxService(BuildTestConfig(), NullLogger<SyncOutboxService>.Instance),
            new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions()));

        await processor.ProcessReadyVersionsBatchAsync(CancellationToken.None);

        await using (var verifyDb = CreateDbContext())
        {
            var qVer = await verifyDb.Versions.AsNoTracking().FirstAsync(v => v.Id == qVerId);
            var lVer = await verifyDb.Versions.AsNoTracking().FirstAsync(v => v.Id == lockedVerId);
            var rVer = await verifyDb.Versions.AsNoTracking().FirstAsync(v => v.Id == readyVerId);

            Assert.Equal(VersionStatus.Processing, qVer.Status);
            Assert.Equal(VersionStatus.Processing, lVer.Status);
            Assert.Equal(VersionStatus.Actual, rVer.Status);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // A-9: Автоочистка SyncOutbox батчами по 1000 строк
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task CleanupService_DeletesExpiredSentAndFailedOutboxEntries_InBatchesOf1000()
    {
        // Убедимся, что БД создана (в т.ч. таблицы Packages/Versions), до вызова EnsureTableAsync
        await using (var initDb = CreateDbContext())
        {
            await initDb.Database.EnsureCreatedAsync();
        }

        var outbox = new SyncOutboxService(BuildTestConfig(), NullLogger<SyncOutboxService>.Instance);
        await outbox.EnsureTableAsync();

        string cs = SqliteConnectionHelper.BuildConnectionString(_dbPath);
        DateTime now = DateTime.UtcNow;
        string oldSentIso = now.AddDays(-10).ToString("O", CultureInfo.InvariantCulture);
        string freshSentIso = now.AddDays(-2).ToString("O", CultureInfo.InvariantCulture);
        string oldFailedIso = now.AddDays(-35).ToString("O", CultureInfo.InvariantCulture);
        string freshFailedIso = now.AddDays(-10).ToString("O", CultureInfo.InvariantCulture);
        string oldPendingIso = now.AddDays(-45).ToString("O", CultureInfo.InvariantCulture);

        await using (var conn = await SqliteConnectionHelper.OpenConfiguredSqliteConnectionAsync(cs))
        {
            await using var tx = await conn.BeginTransactionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = (SqliteTransaction)tx;
            cmd.CommandText = """
                INSERT INTO SyncOutbox (NodeId, PayloadJson, Status, AttemptCount, CreatedAt, LastAttemptAt)
                VALUES ('n1', '[]', @status, 1, @dt, @dt);
                """;
            var pStatus = cmd.Parameters.Add("@status", SqliteType.Integer);
            var pDt = cmd.Parameters.Add("@dt", SqliteType.Text);

            // 1205 старых Sent (> 7 дней) -> проверят >1 батч по 1000 строк
            pStatus.Value = (int)OutboxEntryStatus.Sent;
            pDt.Value = oldSentIso;
            for (int i = 0; i < 1205; i++)
                await cmd.ExecuteNonQueryAsync();

            // 3 свежих Sent (< 7 дней) -> должны остаться
            pDt.Value = freshSentIso;
            for (int i = 0; i < 3; i++)
                await cmd.ExecuteNonQueryAsync();

            // 4 старых Failed (> 30 дней) -> должны удалиться
            pStatus.Value = (int)OutboxEntryStatus.Failed;
            pDt.Value = oldFailedIso;
            for (int i = 0; i < 4; i++)
                await cmd.ExecuteNonQueryAsync();

            // 2 свежих Failed (< 30 дней) -> должны остаться
            pDt.Value = freshFailedIso;
            for (int i = 0; i < 2; i++)
                await cmd.ExecuteNonQueryAsync();

            // 1 старая Pending -> никогда не удаляется cleanup-ом
            pStatus.Value = (int)OutboxEntryStatus.Pending;
            pDt.Value = oldPendingIso;
            await cmd.ExecuteNonQueryAsync();

            await tx.CommitAsync();
        }

        var services = new ServiceCollection();
        services.AddScoped<IApplicationDbContext>(_ => CreateDbContext());
        services.AddSingleton<ISyncOutboxService>(outbox);
        using var sp = services.BuildServiceProvider();

        var cleanup = new CleanupService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<CleanupService>.Instance,
            new TestOptionsMonitor<WorkerOptions>(new WorkerOptions
            {
                ErrorTtlHours = 24,
                OutboxSentRetentionDays = 7,
                OutboxFailedRetentionDays = 30
            }));

        await cleanup.RunCleanupAsync(CancellationToken.None);

        await using (var verifyDb = CreateDbContext())
        {
            var remaining = await verifyDb.SyncOutbox.AsNoTracking().ToListAsync();
            Assert.Equal(6, remaining.Count);
            Assert.Equal(3, remaining.Count(r => r.Status == OutboxEntryStatus.Sent));
            Assert.Equal(2, remaining.Count(r => r.Status == OutboxEntryStatus.Failed));
            Assert.Single(remaining, r => r.Status == OutboxEntryStatus.Pending);
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Helpers & Stubs
    // ═══════════════════════════════════════════════════════════════════════════

    private static async Task<long> ExecuteScalarLongAsync(DbConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private sealed class FailingOutboxService : ISyncOutboxService
    {
        public Task EnsureTableAsync(CancellationToken ct = default) => Task.CompletedTask;

        public Task EnqueueAsync(string nodeId, IReadOnlyList<SyncVersionItem> items, CancellationToken ct = default)
            => throw new InvalidOperationException("Simulated outbox failure");

        public Task EnqueueAsync(string nodeId, IReadOnlyList<SyncVersionItem> items, DbConnection connection, DbTransaction? transaction, CancellationToken ct = default)
            => throw new InvalidOperationException("Simulated transactional outbox failure");

        public Task<IReadOnlyList<SyncOutboxEntry>> GetPendingAsync(int limit = 50, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SyncOutboxEntry>>(Array.Empty<SyncOutboxEntry>());

        public Task<IReadOnlyList<SyncOutboxEntry>> GetPendingAsync(IReadOnlyCollection<string> enabledNodeIds, DateTime utcNow, int limit = 50, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SyncOutboxEntry>>(Array.Empty<SyncOutboxEntry>());

        public Task MarkSentAsync(long entryId, CancellationToken ct = default) => Task.CompletedTask;

        public Task RecordFailureAsync(long entryId, string error, int maxRetries = 5, CancellationToken ct = default) => Task.CompletedTask;

        public Task<(int SentDeleted, int FailedDeleted)> CleanupOldEntriesAsync(int sentRetentionDays, int failedRetentionDays, CancellationToken ct = default)
            => Task.FromResult((0, 0));
    }

    private sealed class CopyStampService : IPdfQrStampService
    {
        public Result StampPdf(QrStampRequest request)
        {
            File.Copy(request.SourceFilePath, request.DestinationFilePath, overwrite: true);
            return Result.Success();
        }
    }

    private sealed class StubOutputStorageService : IOutputStorageService
    {
        public StubOutputStorageService(string outputRoot) => OutputRoot = outputRoot;
        public string OutputRoot { get; }
        public string SourceRoot => string.Empty;
        public bool IsConfigured => true;
        public StorageConnectionStatus ConnectionStatus => StorageConnectionStatus.Connected;
        public string? LastErrorMessage => null;
        public event EventHandler<StorageStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public void TriggerConnectivityProbe() { }
        public string ResolveOutputVersionFolder(string packageFolderPath, string packageName, string versionOutputFolderName)
            => Path.Combine(OutputRoot, packageName, versionOutputFolderName);
        public void Dispose() { }
    }

    private sealed class DelegatingSyncClient : IVerifierSyncClient
    {
        private readonly Func<string, IReadOnlyList<SyncVersionItem>, CancellationToken, Task<SyncDispatchResult>> _send;

        public DelegatingSyncClient(Func<string, IReadOnlyList<SyncVersionItem>, CancellationToken, Task<SyncDispatchResult>> send)
            => _send = send;

        public Task<SyncDispatchResult> SendBatchAsync(string baseUrl, string routeToken, IReadOnlyList<SyncVersionItem> items, int timeoutSeconds, CancellationToken ct)
            => _send(baseUrl, items, ct);

        public Task<bool> CheckHealthAsync(string baseUrl, string healthRouteToken, int timeoutSeconds, CancellationToken ct)
            => Task.FromResult(true);
    }
}
