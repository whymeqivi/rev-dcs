using System.Text.Json;
using DocumentControl.Application.Common;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Options;
using DocumentControl.Application.Services;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Sync;
using DocumentControl.Tests.Harness;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

/// <summary>
/// Автотесты фильтрации целей (комплект/версия) и отзыва версий из производства (Canceled = 4).
/// </summary>
public sealed class F8_TargetFilteringAndCancelVersionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public F8_TargetFilteringAndCancelVersionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dcs_f8_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test_dcs.db");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 1. Тесты фильтрации целей: FileReadinessHelper.ValidatePackageTarget & ValidateVersionTarget
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void ValidatePackageTarget_RejectsSingleDocxFile_AndSinglePdfFile()
    {
        string docxFile = Path.Combine(_tempDir, "Пояснительная_записка.docx");
        string pdfFile = Path.Combine(_tempDir, "Чертеж_КЖ1.pdf");
        File.WriteAllText(docxFile, "dummy docx content");
        File.WriteAllText(pdfFile, "%PDF-1.4 dummy");

        var docxRes = FileReadinessHelper.ValidatePackageTarget(docxFile);
        var pdfRes = FileReadinessHelper.ValidatePackageTarget(pdfFile);

        Assert.True(docxRes.IsFailure);
        Assert.Contains("Комплектом может быть только папка", docxRes.Error);

        Assert.True(pdfRes.IsFailure);
        Assert.Contains("Комплектом может быть только папка", pdfRes.Error);
    }

    [Fact]
    public void ValidatePackageTarget_AllowsExistingDirectory()
    {
        string packageDir = Path.Combine(_tempDir, "Комплект_КЖ-01");
        Directory.CreateDirectory(packageDir);

        var res = FileReadinessHelper.ValidatePackageTarget(packageDir);

        Assert.True(res.IsSuccess);
    }

    [Fact]
    public void ValidateVersionTarget_RejectsSingleDocxFile()
    {
        string docxFile = Path.Combine(_tempDir, "Ведомость.docx");
        File.WriteAllText(docxFile, "dummy docx");

        var res = FileReadinessHelper.ValidateVersionTarget(docxFile);

        Assert.True(res.IsFailure);
        Assert.Contains("не может быть зарегистрирован как отдельная версия", res.Error);
    }

    [Fact]
    public void ValidateVersionTarget_RejectsFolderWithoutPdfFiles()
    {
        string folderNoPdf = Path.Combine(_tempDir, "Папка_без_PDF");
        Directory.CreateDirectory(folderNoPdf);
        File.WriteAllText(Path.Combine(folderNoPdf, "Расчет.docx"), "docx content");
        File.WriteAllText(Path.Combine(folderNoPdf, "Спецификация.xlsx"), "xlsx content");

        var res = FileReadinessHelper.ValidateVersionTarget(folderNoPdf);

        Assert.True(res.IsFailure);
        Assert.Contains("не содержит ни одного PDF-документа", res.Error);
    }

    [Fact]
    public void ValidateVersionTarget_RejectsFolderWherePdfIsOnlyInOutputSubfolder()
    {
        string folderOnlyOutput = Path.Combine(_tempDir, "Папка_только_output");
        string outputSub = Path.Combine(folderOnlyOutput, "_output");
        Directory.CreateDirectory(outputSub);
        File.WriteAllText(Path.Combine(outputSub, "stamped.pdf"), "%PDF-1.4");
        File.WriteAllText(Path.Combine(folderOnlyOutput, "notes.docx"), "docx");

        var res = FileReadinessHelper.ValidateVersionTarget(folderOnlyOutput);

        Assert.True(res.IsFailure);
        Assert.Contains("не содержит ни одного PDF-документа", res.Error);
    }

    [Fact]
    public void ValidateVersionTarget_IgnoresTemporaryAndHiddenPdfFiles()
    {
        string folderTempOnly = Path.Combine(_tempDir, "Папка_только_временные_PDF");
        Directory.CreateDirectory(folderTempOnly);
        File.WriteAllText(Path.Combine(folderTempOnly, "~$Чертеж.pdf"), "%PDF-1.4 temp lock");
        File.WriteAllText(Path.Combine(folderTempOnly, ".hidden.pdf"), "%PDF-1.4 hidden");

        var res = FileReadinessHelper.ValidateVersionTarget(folderTempOnly);

        Assert.True(res.IsFailure);
        Assert.Contains("не содержит ни одного PDF-документа", res.Error);
    }

    [Fact]
    public void ValidateVersionTarget_AllowsSinglePdfFile_AndFolderWithPdfPlusDocx()
    {
        // Одиночный PDF
        string singlePdf = Path.Combine(_tempDir, "Чертеж_АР-01.pdf");
        File.WriteAllText(singlePdf, "%PDF-1.4 valid");

        var singlePdfRes = FileReadinessHelper.ValidateVersionTarget(singlePdf);
        Assert.True(singlePdfRes.IsSuccess);

        // Папка с PDF + DOCX
        string albumFolder = Path.Combine(_tempDir, "Альбом_Изм1");
        Directory.CreateDirectory(albumFolder);
        File.WriteAllText(Path.Combine(albumFolder, "Лист1.pdf"), "%PDF-1.4");
        File.WriteAllText(Path.Combine(albumFolder, "Пояснительная.docx"), "docx");

        var folderRes = FileReadinessHelper.ValidateVersionTarget(albumFolder);
        Assert.True(folderRes.IsSuccess);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 2. Тесты отзыва версии: DocumentPackage.CancelVersion & CancelVersionAsync
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void DocumentPackage_CancelVersion_SetsCanceledStatus_AndPreventsAutoRollbackToObsolete()
    {
        var pkg = new DocumentPackage("КЖ-10 Фундаменты", Path.Combine(_tempDir, "КЖ-10"));
        pkg.MarkAsRegistered();

        // Выпускаем Версию 1 (Actual)
        var v1 = pkg.CreateNewVersion("v1.pdf", isFolder: false);
        TestEntityHelper.SetVersionId(v1, 101);
        pkg.PromoteVersionToActual(101);
        Assert.Equal(VersionStatus.Actual, v1.Status);

        // Выпускаем Версию 2 (Actual), Версия 1 становится Obsolete
        var v2 = pkg.CreateNewVersion("v2.pdf", isFolder: false);
        TestEntityHelper.SetVersionId(v2, 102);
        pkg.PromoteVersionToActual(102);
        Assert.Equal(VersionStatus.Obsolete, v1.Status);
        Assert.Equal(VersionStatus.Actual, v2.Status);

        // Отзываем Версию 2 из производства -> Canceled (4)
        pkg.CancelVersion(102);

        Assert.Equal(VersionStatus.Canceled, v2.Status);
        Assert.Equal(4, (int)v2.Status);
        Assert.NotNull(v2.ObsoletedAt);

        // ИНВАРИАНТ БЕЗОПАСНОСТИ: Старая версия v1 НЕ должна автоматически становиться Actual!
        Assert.Equal(VersionStatus.Obsolete, v1.Status);

        // Даже при вызове RestoreLatestValidVersionIfNoneActual() или сбое новой версии v3 —
        // v1 обязана остаться Obsolete, т.к. последняя выпущенная версия v2 была намеренно отозвана!
        pkg.RestoreLatestValidVersionIfNoneActual();
        Assert.Equal(VersionStatus.Obsolete, v1.Status);
        Assert.Equal(VersionStatus.Canceled, v2.Status);

        var v3 = pkg.CreateNewVersion("v3_broken.pdf", isFolder: false);
        TestEntityHelper.SetVersionId(v3, 103);
        pkg.MarkVersionAsFailed(103, "Corrupted PDF");

        Assert.Equal(VersionStatus.Obsolete, v1.Status);
        Assert.Equal(VersionStatus.Canceled, v2.Status);
        Assert.Equal(VersionStatus.Error, v3.Status);
    }

    [Fact]
    public async Task VersionService_CancelVersionAsync_TransitionsToStatus4_AndEnqueuesSyncOutboxWithStatus4()
    {
        // Arrange: создаём реальную SQLite БД для EF Core и SyncOutboxService
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=True")
            .Options;

        await using var db = new AppDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var pkg = new DocumentPackage("75-АР Архитектура", Path.Combine(_tempDir, "75-АР"));
        pkg.MarkAsRegistered();
        var v1 = pkg.CreateNewVersion("75-АР_Изм1.pdf", isFolder: false);
        db.Packages.Add(pkg);
        await db.SaveChangesAsync();

        pkg.PromoteVersionToActual(v1.Id);
        await db.SaveChangesAsync();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = _dbPath
            })
            .Build();

        var outboxService = new SyncOutboxService(config, NullLogger<SyncOutboxService>.Instance);
        await outboxService.EnsureTableAsync();

        var nodesMonitor = new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions
        {
            VerifierNodes =
            [
                new VerifierNodeConfig
                {
                    Id = "node-1",
                    Name = "Main Edge Verifier",
                    BaseUrl = "http://127.0.0.1:5100",
                    RouteToken = "test-route-token-1234",
                    IsEnabled = true
                }
            ]
        });

        var storageOpts = new TestOptionsMonitor<StorageOptions>(new StorageOptions
        {
            SourceRoot = _tempDir,
            OutputRoot = Path.Combine(_tempDir, "Out")
        });
        var workerOpts = new TestOptionsMonitor<WorkerOptions>(new WorkerOptions());
        var pathValidator = new PathValidatorService(new TestOptionsMonitor<SecurityOptions>(new SecurityOptions { AllowedRoots = [_tempDir] }));

        var versionService = new VersionService(
            db,
            pathValidator,
            storageOpts,
            workerOpts,
            NullLogger<VersionService>.Instance,
            outboxService,
            nodesMonitor);

        // Act: отзываем версию
        var cancelResult = await versionService.CancelVersionAsync(v1.Id, "Отозван по письму ГИПа №45");

        // Assert
        Assert.True(cancelResult.IsSuccess);

        var updatedVersion = await db.Versions.FirstAsync(v => v.Id == v1.Id);
        Assert.Equal(VersionStatus.Canceled, updatedVersion.Status);
        Assert.Equal("Отозван по письму ГИПа №45", updatedVersion.Note);

        // Проверяем, что в SyncOutbox появилась запись со статусом 4 (Canceled)
        var pending = await outboxService.GetPendingAsync(10);
        Assert.Single(pending);
        Assert.Equal("node-1", pending[0].NodeId);

        var payloadItems = JsonSerializer.Deserialize<List<SyncVersionItem>>(
            pending[0].PayloadJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        Assert.NotNull(payloadItems);
        Assert.Single(payloadItems!);
        Assert.Equal(v1.Id, payloadItems![0].Id);
        Assert.Equal(4, payloadItems[0].Status); // 4 = Canceled
        Assert.Equal("Отозван по письму ГИПа №45", payloadItems[0].Note);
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
