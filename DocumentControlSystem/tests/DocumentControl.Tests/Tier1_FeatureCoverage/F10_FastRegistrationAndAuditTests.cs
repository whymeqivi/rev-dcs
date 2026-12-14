using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using DocumentControl.Application.DTOs;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Security;
using DocumentControl.Application.Services;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Infrastructure.Services;
using DocumentControl.Tests.Harness;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

/// <summary>
/// Автотесты индексной фильтрации иерархии (fail-fast без full-table scan на больших БД)
/// и аудита действий пользователей по регистрации комплектов, версий и пакетных операций.
/// </summary>
public sealed class F10_FastRegistrationAndAuditTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public F10_FastRegistrationAndAuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dcs_f10_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_perf_audit.db");
    }

    private AppDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=True")
            .Options;
        return new AppDbContext(options);
    }

    private (PackageService PackageSvc, VersionService VersionSvc, BatchRegistrationService BatchSvc) CreateServices(AppDbContext db)
    {
        var securityOpts = new TestOptionsMonitor<SecurityOptions>(new SecurityOptions { AllowedRoots = [_tempDir] });
        var storageOpts = new TestOptionsMonitor<StorageOptions>(new StorageOptions
        {
            SourceRoot = _tempDir,
            OutputRoot = Path.Combine(_tempDir, "_OutputRoot")
        });
        var monitorOpts = new TestOptionsMonitor<FileMonitorOptions>(new FileMonitorOptions { WatchPath = _tempDir });
        var workerOpts = new TestOptionsMonitor<WorkerOptions>(new WorkerOptions());
        var validator = new PathValidatorService(securityOpts);

        var packageSvc = new PackageService(
            db, validator, storageOpts, monitorOpts, workerOpts, NullLogger<PackageService>.Instance);

        var versionSvc = new VersionService(
            db, validator, storageOpts, workerOpts, NullLogger<VersionService>.Instance);

        var batchSvc = new BatchRegistrationService(
            db, validator, packageSvc, versionSvc, storageOpts, monitorOpts, workerOpts, NullLogger<BatchRegistrationService>.Instance);

        return (packageSvc, versionSvc, batchSvc);
    }

    private static void MakePathSettled(string path)
    {
        var past = DateTime.UtcNow.AddSeconds(-10);
        if (Directory.Exists(path))
        {
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                File.SetLastWriteTimeUtc(f, past);
            }
            Directory.SetLastWriteTimeUtc(path, past);
        }
        else if (File.Exists(path))
        {
            File.SetLastWriteTimeUtc(path, past);
        }
    }

    [Fact]
    public async Task RegistrationServices_FailFastOnNonExistentPaths_AndUseSqliteFolderPathIndex()
    {
        await using var db = CreateDbContext();
        await db.Database.EnsureCreatedAsync();

        // Быстро наполняем БД тысячами комплектов и десятками тысяч версий через транзакцию SQLite
        await using (var conn = new SqliteConnection($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=True"))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();

            await using var pkgCmd = conn.CreateCommand();
            pkgCmd.Transaction = (SqliteTransaction)tx;
            pkgCmd.CommandText = """
                INSERT INTO Packages (PackageId, Name, FolderPath, Status, CreatedAt)
                VALUES ($id, $name, $path, 2, '2026-01-01T00:00:00Z');
                """;
            var pId = pkgCmd.Parameters.Add("$id", SqliteType.Text);
            var pName = pkgCmd.Parameters.Add("$name", SqliteType.Text);
            var pPath = pkgCmd.Parameters.Add("$path", SqliteType.Text);

            await using var verCmd = conn.CreateCommand();
            verCmd.Transaction = (SqliteTransaction)tx;
            verCmd.CommandText = """
                INSERT INTO Versions (PackageId, SequenceNumber, RawSourceName, IsFolder, Status, PublishedAt)
                VALUES ($pkgId, $seq, $src, 0, 1, '2026-01-01T00:00:00Z');
                """;
            var vPkgId = verCmd.Parameters.Add("$pkgId", SqliteType.Text);
            var vSeq = verCmd.Parameters.Add("$seq", SqliteType.Integer);
            var vSrc = verCmd.Parameters.Add("$src", SqliteType.Text);

            for (int i = 0; i < 3000; i++)
            {
                string guid = Guid.NewGuid().ToString().ToUpperInvariant();
                pId.Value = guid;
                pName.Value = $"Комплект-{i:D5}";
                pPath.Value = Path.Combine(_tempDir, "SeededArchive", $"Section_{i / 100:D2}", $"Pkg_{i:D5}");
                await pkgCmd.ExecuteNonQueryAsync();

                vPkgId.Value = guid;
                for (int s = 1; s <= 5; s++)
                {
                    vSeq.Value = s;
                    vSrc.Value = $"rev_{s}.pdf";
                    await verCmd.ExecuteNonQueryAsync();
                }
            }

            await tx.CommitAsync();

            // Проверяем реальный SQL, генерируемый EF Core для диапазонного поиска потомков, и его EXPLAIN QUERY PLAN
            string samplePrefix = Path.Combine(_tempDir, "SeededArchive") + Path.DirectorySeparatorChar;
            string sampleUpper = samplePrefix[..^1] + (char)(samplePrefix[^1] + 1);
            string efGeneratedSql = db.Packages
                .AsNoTracking()
                .Where(p => string.Compare(p.FolderPath, samplePrefix) >= 0 && string.Compare(p.FolderPath, sampleUpper) < 0)
                .Select(p => p.PackageId)
                .ToQueryString();

            Assert.DoesNotContain("CASE WHEN", efGeneratedSql, StringComparison.OrdinalIgnoreCase);

            await using var explainCmd = conn.CreateCommand();
            explainCmd.CommandText = """
                EXPLAIN QUERY PLAN
                SELECT "p"."PackageId"
                FROM "Packages" AS "p"
                WHERE "p"."FolderPath" >= $pfx AND "p"."FolderPath" < $upper;
                """;
            explainCmd.Parameters.AddWithValue("$pfx", samplePrefix);
            explainCmd.Parameters.AddWithValue("$upper", sampleUpper);

            var planLines = new List<string>();
            await using (var reader = await explainCmd.ExecuteReaderAsync())
            {
                while (await reader.ReadAsync())
                {
                    planLines.Add(reader.GetString(3));
                }
            }

            Assert.Contains(planLines, line =>
                line.Contains("SEARCH", StringComparison.OrdinalIgnoreCase) &&
                line.Contains("IX_Packages_FolderPath", StringComparison.OrdinalIgnoreCase));
        }

        var (packageSvc, versionSvc, batchSvc) = CreateServices(db);

        // 1. Fail-fast проверка несуществующих путей
        string missingPkg = Path.Combine(_tempDir, "NonExistent_Folder_XYZ");
        string missingVer = Path.Combine(_tempDir, "NonExistent_Folder_XYZ", "missing.pdf");

        var sw = Stopwatch.StartNew();
        var missingPkgRes = await packageSvc.RegisterOrRetryAsync(missingPkg);
        var missingVerRes = await versionSvc.RegisterNewVersionAsync(missingVer);
        var missingBatchRes = await batchSvc.PreviewAsync(
        [
            new BatchRequestItem(missingPkg, BatchActionType.RegisterPackage),
            new BatchRequestItem(missingVer, BatchActionType.AddVersion)
        ]);
        sw.Stop();

        Assert.True(missingPkgRes.IsFailure);
        Assert.Contains("не существует", missingPkgRes.Error);
        Assert.True(missingVerRes.IsFailure);
        Assert.Contains("не существует", missingVerRes.Error);
        Assert.Equal(2, missingBatchRes.WillFailCount);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Fail-fast checks took too long: {sw.ElapsedMilliseconds} ms");

        // 2. Быстрая регистрация реального комплекта и версии на фоне 3000 комплектов / 15000 версий
        string realPkgDir = Path.Combine(_tempDir, "LiveProject", "КЖ-201");
        Directory.CreateDirectory(realPkgDir);
        string v1Pdf = Path.Combine(realPkgDir, "КЖ-201_Изм1.pdf");
        await File.WriteAllTextAsync(v1Pdf, "%PDF-1.4 valid content");
        MakePathSettled(realPkgDir);

        sw.Restart();
        var regPkgRes = await packageSvc.RegisterOrRetryAsync(realPkgDir, "Первичный выпуск");
        Assert.True(regPkgRes.IsSuccess, regPkgRes.Error);

        var regVerRes = await versionSvc.RegisterNewVersionAsync(v1Pdf, "Изм. 1");
        Assert.True(regVerRes.IsSuccess, regVerRes.Error);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 1000, $"Indexed registration took too long: {sw.ElapsedMilliseconds} ms");

        // 3. Проверка обнаружения иерархических конфликтов через индексную выборку:
        //    а) Вложенная папка внутри зарегистрированного комплекта
        string nestedDir = Path.Combine(realPkgDir, "NestedSubPkg");
        Directory.CreateDirectory(nestedDir);
        MakePathSettled(nestedDir);
        var nestedRes = await packageSvc.RegisterOrRetryAsync(nestedDir);
        Assert.True(nestedRes.IsFailure);
        Assert.Contains("находится внутри уже зарегистрированного комплекта", nestedRes.Error);

        //    б) Родительская папка, содержащая внутри себя зарегистрированный комплект
        string parentContainerDir = Path.Combine(_tempDir, "LiveProject");
        MakePathSettled(parentContainerDir);
        var parentRes = await packageSvc.RegisterOrRetryAsync(parentContainerDir);
        Assert.True(parentRes.IsFailure);
        Assert.Contains("содержит внутри себя уже зарегистрированный комплект", parentRes.Error);

        //    в) Дублирующаяся версия в том же комплекте
        var dupVerRes = await versionSvc.RegisterNewVersionAsync(v1Pdf);
        Assert.True(dupVerRes.IsFailure);
        Assert.Contains("уже была зарегистрирована", dupVerRes.Error);
    }

    [Fact]
    public async Task DashboardAndPackagesPages_LogPackageVersionAndBatchActions_ToAuditService()
    {
        await using var db = CreateDbContext();
        await db.Database.EnsureCreatedAsync();

        var (packageSvc, versionSvc, batchSvc) = CreateServices(db);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = _dbPath
            })
            .Build();

        var auditOptions = new UserActionsLogOptions
        {
            IsEnabled = true,
            LogAdminActions = true,
            LogDirectory = _tempDir,
            FileName = "user_actions.log"
        };
        var auditService = UserActionAuditService.Create(
            auditOptions, config, NullLogger<UserActionAuditService>.Instance);

        var monitorOptions = new TestOptionsMonitor<FileMonitorOptions>(new FileMonitorOptions { WatchPath = _tempDir });
        var dashboardModel = new DocumentControl.Web.Pages.Dashboard.IndexModel(
            packageSvc,
            batchSvc,
            new ChangeTrackingService(monitorOptions),
            new TestOptionsMonitor<StorageOptions>(new StorageOptions { SourceRoot = _tempDir }),
            monitorOptions,
            auditService);

        SetPageUser(dashboardModel, "pto_editor", RbacPolicies.RoleEditor, "10.20.30.40");

        // 1. Неудачная регистрация комплекта (несуществующая папка) -> логируется с Success = false
        dashboardModel.FolderPath = Path.Combine(_tempDir, "Missing_Pkg_For_Audit");
        dashboardModel.PackageNote = "Тест отказа";
        await dashboardModel.OnPostRegisterAsync();

        // 2. Успешная регистрация комплекта -> логируется с Success = true
        string pkgPath = Path.Combine(_tempDir, "АР-500");
        Directory.CreateDirectory(pkgPath);
        string verPath = Path.Combine(pkgPath, "АР-500_v1.pdf");
        await File.WriteAllTextAsync(verPath, "%PDF-1.4");
        MakePathSettled(pkgPath);

        dashboardModel.FolderPath = pkgPath;
        dashboardModel.PackageNote = "Шифр АР-500";
        await dashboardModel.OnPostRegisterAsync();

        // 3. Успешная регистрация версии -> логируется RegisterVersion с Success = true
        dashboardModel.VersionPath = verPath;
        dashboardModel.VersionNote = "Листы 1-10";
        await dashboardModel.OnPostPublishVersionAsync(versionSvc);

        // 4. Пакетная регистрация (BatchRegister) -> логируется со сводкой элементов
        string batchPkgPath = Path.Combine(_tempDir, "КМ-600");
        Directory.CreateDirectory(batchPkgPath);
        MakePathSettled(batchPkgPath);

        var batchReq = new DocumentControl.Web.Pages.Dashboard.BatchAjaxRequest
        {
            Items =
            [
                new DocumentControl.Web.Pages.Dashboard.BatchAjaxItem { FullPath = batchPkgPath, Action = 0 }
            ]
        };
        await dashboardModel.OnPostBatchConfirmAsync(batchReq, CancellationToken.None);

        // Проверяем записи в журнале аудита и фильтрацию на странице /audit
        var events = await auditService.GetRecentEventsAsync(50);

        Assert.Contains(events, e =>
            e.Action == "RegisterPackage" &&
            !e.Success &&
            e.Username == "pto_editor" &&
            e.IpAddress == "10.20.30.40");

        Assert.Contains(events, e =>
            e.Action == "RegisterPackage" &&
            e.Success &&
            e.Target == pkgPath &&
            e.Details == "Шифр АР-500");

        Assert.Contains(events, e =>
            e.Action == "RegisterVersion" &&
            e.Success &&
            e.Target == verPath &&
            e.Details == "Листы 1-10");

        Assert.Contains(events, e =>
            e.Action == "BatchRegister" &&
            e.Success &&
            e.Details != null &&
            e.Details.Contains("В очереди: 1"));

        // Проверяем фильтрацию по новым типам действий в Audit/IndexModel
        var auditPage = new DocumentControl.Web.Pages.Audit.IndexModel(auditService)
        {
            ActionFilter = "RegisterPackage"
        };
        SetPageUser(auditPage, "pto_editor", RbacPolicies.RoleEditor, "10.20.30.40");
        var pageRes = await auditPage.OnGetAsync(CancellationToken.None);
        Assert.IsType<PageResult>(pageRes);
        Assert.Equal(2, auditPage.Events.Count);
    }

    private static void SetPageUser(PageModel pageModel, string username, string role, string remoteIp)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, username),
            new(ClaimTypes.Role, role)
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestCookie"));
        var httpContext = new DefaultHttpContext { User = principal };
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        pageModel.PageContext = new PageContext { HttpContext = httpContext };
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
