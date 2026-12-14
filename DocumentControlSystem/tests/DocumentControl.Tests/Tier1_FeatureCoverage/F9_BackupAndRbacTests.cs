using System.IO.Compression;
using System.Security.Claims;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Security;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Infrastructure.Services;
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
/// Комплексные тесты сервиса горячего резервного копирования (BackupService)
/// и ролевой модели управления доступом (UserAuthService / RBAC).
/// </summary>
public sealed class F9_BackupAndRbacTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _backupDir;
    private readonly string _dbPath;
    private readonly string _webSettingsPath;
    private readonly string _workerSettingsPath;
    private readonly string _nodesConfigPath;
    private readonly string _masterKeyPath;

    public F9_BackupAndRbacTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dcs_f9_tests_{Guid.NewGuid():N}");
        _backupDir = Path.Combine(_tempDir, "backups");
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(_backupDir);

        _dbPath = Path.Combine(_tempDir, "document_control.db");
        _webSettingsPath = Path.Combine(_tempDir, "web_appsettings.json");
        _workerSettingsPath = Path.Combine(_tempDir, "worker_appsettings.json");
        _nodesConfigPath = Path.Combine(_tempDir, "nodes.json");
        _masterKeyPath = Path.Combine(_tempDir, "dcs_master.key");

        File.WriteAllText(_webSettingsPath, """{"Stamp": {"BadgeText": "ORIGINAL_WEB"}}""");
        File.WriteAllText(_workerSettingsPath, """{"Stamp": {"BadgeText": "ORIGINAL_WORKER"}}""");
        File.WriteAllText(_nodesConfigPath, """{"VerifierNodes": [{"Id": "node-1"}]}""");
        File.WriteAllText(_masterKeyPath, "SECRET_PRIVATE_KEY_HEX_DO_NOT_LEAK");
    }

    private IConfiguration CreateTestConfiguration()
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = _dbPath,
                ["Backup:Directory"] = _backupDir,
                ["Backup:WebAppSettingsPath"] = _webSettingsPath,
                ["Backup:WorkerAppSettingsPath"] = _workerSettingsPath,
                ["Backup:NodesConfigPath"] = _nodesConfigPath,
                ["Security:PrivateKeyPath"] = _masterKeyPath
            })
            .Build();
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 3. Тесты BackupService (Онлайн-бэкап SQLite, Zero-Trust без ключа, CWE-22)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task BackupService_CreatesHotSqliteAndConfigsArchive_AndNeverIncludesPrivateKey()
    {
        // Arrange: создаём БД с 1 комплектом и 2 версиями
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=True")
            .Options;

        await using (var db = new AppDbContext(dbOptions))
        {
            await db.Database.EnsureCreatedAsync();
            var pkg = new DocumentPackage("КЖ-500 Тестовый комплект", Path.Combine(_tempDir, "КЖ-500"));
            pkg.MarkAsRegistered();
            pkg.CreateNewVersion("v1.pdf", isFolder: false);
            pkg.CreateNewVersion("v2.pdf", isFolder: false);
            db.Packages.Add(pkg);
            await db.SaveChangesAsync();
        }

        var config = CreateTestConfiguration();
        var backupService = new BackupService(config, NullLogger<BackupService>.Instance);

        // Act
        var result = await backupService.CreateBackupAsync("Релизный бэкап ПТО");

        // Assert
        Assert.True(result.IsSuccess);
        Assert.NotNull(result.Value);
        Assert.Equal("Релизный бэкап ПТО", result.Value!.Label);
        Assert.Equal(1, result.Value.PackagesCount);
        Assert.Equal(2, result.Value.VersionsCount);

        string zipPath = backupService.GetBackupFilePath(result.Value.FileName);
        Assert.True(File.Exists(zipPath));

        using (var zip = ZipFile.OpenRead(zipPath))
        {
            var entryNames = zip.Entries.Select(e => e.FullName).ToList();

            Assert.Contains("document_control.db", entryNames);
            Assert.Contains("web_appsettings.json", entryNames);
            Assert.Contains("worker_appsettings.json", entryNames);
            Assert.Contains("nodes.json", entryNames);
            Assert.Contains("backup_manifest.json", entryNames);

            // ZERO-TRUST ИНВАРИАНТ (CWE-312): Приватный ключ dcs_master.key НИКОГДА не должен быть в веб-бэкапе!
            Assert.DoesNotContain(entryNames, e => e.Contains("dcs_master.key", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(entryNames, e => e.EndsWith(".key", StringComparison.OrdinalIgnoreCase));
        }

        // Проверяем ListBackups()
        var list = backupService.ListBackups();
        Assert.Single(list);
        Assert.Equal(result.Value.FileName, list[0].FileName);
        Assert.Equal("Релизный бэкап ПТО", list[0].Label);
    }

    [Fact]
    public async Task BackupService_RestoreSettingsFromBackup_RestoresConfigFiles_AndDeleteBackupRemovesFile()
    {
        var config = CreateTestConfiguration();
        var backupService = new BackupService(config, NullLogger<BackupService>.Instance);

        var createRes = await backupService.CreateBackupAsync("Before config change");
        Assert.True(createRes.IsSuccess);
        string fileName = createRes.Value!.FileName;

        // Имитируем порчу/изменение конфигов
        await File.WriteAllTextAsync(_webSettingsPath, """{"Stamp": {"BadgeText": "MODIFIED_WEB"}}""");
        await File.WriteAllTextAsync(_workerSettingsPath, """{"Stamp": {"BadgeText": "MODIFIED_WORKER"}}""");
        await File.WriteAllTextAsync(_nodesConfigPath, """{"VerifierNodes": []}""");

        // Act: восстанавливаем настройки из бэкапа
        var restoreRes = await backupService.RestoreSettingsFromBackupAsync(fileName);
        Assert.True(restoreRes.IsSuccess);

        // Assert: оригинальные настройки восстановлены
        Assert.Contains("ORIGINAL_WEB", await File.ReadAllTextAsync(_webSettingsPath));
        Assert.Contains("ORIGINAL_WORKER", await File.ReadAllTextAsync(_workerSettingsPath));
        Assert.Contains("node-1", await File.ReadAllTextAsync(_nodesConfigPath));

        // Удаляем бэкап
        var deleteRes = backupService.DeleteBackup(fileName);
        Assert.True(deleteRes.IsSuccess);
        Assert.Empty(backupService.ListBackups());
    }

    [Theory]
    [InlineData("../secret.zip")]
    [InlineData("..\\secret.zip")]
    [InlineData("../../etc/passwd")]
    [InlineData("C:\\Windows\\System32\\cmd.exe")]
    [InlineData("/etc/shadow")]
    [InlineData("dcs_master.key")]
    [InlineData("malicious.exe")]
    [InlineData("subfolder/backup.zip")]
    public async Task BackupService_BlocksPathTraversal_AndNonZipFiles_Cwe22(string maliciousFileName)
    {
        var config = CreateTestConfiguration();
        var backupService = new BackupService(config, NullLogger<BackupService>.Instance);

        // 1. GetBackupFilePath обязан выбрасывать ArgumentException при попытке обхода пути
        Assert.Throws<ArgumentException>(() => backupService.GetBackupFilePath(maliciousFileName));

        // 2. DeleteBackup обязан возвращать Failure
        var delRes = backupService.DeleteBackup(maliciousFileName);
        Assert.True(delRes.IsFailure);

        // 3. RestoreSettingsFromBackupAsync обязан возвращать Failure
        var restRes = await backupService.RestoreSettingsFromBackupAsync(maliciousFileName);
        Assert.True(restRes.IsFailure);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 4. Тесты UserAuthService и RBAC (Сидинг, PBKDF2, Защита последнего Админа)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task UserAuthService_SeedsDefaultAccounts_AndAuthenticatesWithPbkdf2()
    {
        var config = CreateTestConfiguration();
        var authService = new UserAuthService(config, NullLogger<UserAuthService>.Instance);

        // Act: первичный сидинг
        await authService.EnsureSeededAsync();

        // Assert: по умолчанию создаётся только стандартный аккаунт admin
        var users = await authService.GetAllUsersAsync();
        Assert.Single(users);
        Assert.Equal("admin", users[0].Username);
        Assert.Null(await authService.GetUserByUsernameAsync("engineer"));
        Assert.Null(await authService.GetUserByUsernameAsync("guest"));

        // Проверяем вход для admin по сгенерированному bootstrap-паролю
        string? initialAdminPass = authService.TryReadInitialAdminPassword();
        Assert.False(string.IsNullOrWhiteSpace(initialAdminPass));
        var adminAuth = await authService.AuthenticateAsync("admin", initialAdminPass!);
        Assert.True(adminAuth.IsSuccess);
        Assert.True(adminAuth.Value!.MustChangePassword);
        Assert.Equal(SystemRole.Administrator, adminAuth.Value.Role);
        Assert.Equal(RbacPolicies.RoleAdministrator, adminAuth.Value.RoleClaimName);

        // Явно создаём тестовые учётные записи Editor и Guest и проверяем их аутентификацию
        var createEditorRes = await authService.CreateUserAsync("editor_test", "Тестовый Редактор", "Editor123!", SystemRole.Editor);
        Assert.True(createEditorRes.IsSuccess);
        Assert.Equal("Редактор", createEditorRes.Value!.RoleDisplayLabel);

        var createGuestRes = await authService.CreateUserAsync("guest_test", "Тестовый Гость", "Guest123!", SystemRole.Guest);
        Assert.True(createGuestRes.IsSuccess);

        var editorAuth = await authService.AuthenticateAsync("editor_test", "Editor123!");
        Assert.True(editorAuth.IsSuccess);
        Assert.Equal(SystemRole.Editor, editorAuth.Value!.Role);
        Assert.Equal(RbacPolicies.RoleEditor, editorAuth.Value.RoleClaimName);

        var guestAuth = await authService.AuthenticateAsync("guest_test", "Guest123!");
        Assert.True(guestAuth.IsSuccess);
        Assert.Equal(SystemRole.Guest, guestAuth.Value!.Role);
        Assert.Equal(RbacPolicies.RoleGuest, guestAuth.Value.RoleClaimName);

        // Неверный пароль отклоняется
        var wrongPass = await authService.AuthenticateAsync("admin", "WrongPassword123!");
        Assert.True(wrongPass.IsFailure);

        // Несуществующий пользователь отклоняется
        var unknownUser = await authService.AuthenticateAsync("nonexistent_user", "Admin123!");
        Assert.True(unknownUser.IsFailure);
    }

    [Fact]
    public async Task UserAuthService_ProtectsLastActiveAdministrator_FromDeactivationOrDemotion()
    {
        var config = CreateTestConfiguration();
        var authService = new UserAuthService(config, NullLogger<UserAuthService>.Instance);
        await authService.EnsureSeededAsync();

        var admin = await authService.GetUserByUsernameAsync("admin");
        Assert.NotNull(admin);

        // Попытка заблокировать единственного активного Администратора (Владельца) -> ОШИБКА
        var deactivateLastAdmin = await authService.SetUserActiveAsync(admin!.Id, isActive: false);
        Assert.True(deactivateLastAdmin.IsFailure);
        Assert.Contains("Владельца", deactivateLastAdmin.Error);

        // Попытка понизить в роли единственного активного Администратора (Владельца) -> ОШИБКА
        var demoteLastAdmin = await authService.ChangeUserRoleAsync(admin.Id, SystemRole.Editor);
        Assert.True(demoteLastAdmin.IsFailure);
        Assert.Contains("Владельца", demoteLastAdmin.Error);

        // Создаём второго Администратора
        var secondAdminRes = await authService.CreateUserAsync(
            "admin2",
            "Второй Администратор",
            "SecondAdmin123!",
            SystemRole.Administrator);
        Assert.True(secondAdminRes.IsSuccess);

        // Владельца (первого Администратора) по-прежнему нельзя понизить или заблокировать даже при наличии второго админа
        var demoteOwner = await authService.ChangeUserRoleAsync(admin.Id, SystemRole.Editor, admin.Id);
        Assert.True(demoteOwner.IsFailure);
        Assert.Contains("Владельца", demoteOwner.Error);

        // Зато второго Администратора Владелец может понизить в роли и заблокировать
        var demoteSecondAdmin = await authService.ChangeUserRoleAsync(secondAdminRes.Value!.Id, SystemRole.Editor, admin.Id);
        Assert.True(demoteSecondAdmin.IsSuccess);
    }

    [Fact]
    public async Task UserAuthService_PrimaryAdminProtection_EnforcesOwnerRules()
    {
        var config = CreateTestConfiguration();
        var authService = new UserAuthService(config, NullLogger<UserAuthService>.Instance);
        await authService.EnsureSeededAsync();

        var owner = await authService.GetUserByUsernameAsync("admin");
        Assert.NotNull(owner);

        int? primaryId = await authService.GetPrimaryAdminIdAsync();
        Assert.Equal(owner!.Id, primaryId);

        var secondAdminRes = await authService.CreateUserAsync(
            "admin2",
            "Второй Администратор",
            "SecondAdmin123!",
            SystemRole.Administrator);
        Assert.True(secondAdminRes.IsSuccess);
        var admin2 = secondAdminRes.Value!;

        // 1. Второй админ НЕ может сбросить пароль Владельца, понизить, заблокировать или удалить Владельца
        Assert.True((await authService.ResetPasswordAsync(owner.Id, "Hacked123!", admin2.Id)).IsFailure);
        Assert.True((await authService.ChangeUserRoleAsync(owner.Id, SystemRole.Guest, admin2.Id)).IsFailure);
        Assert.True((await authService.SetUserActiveAsync(owner.Id, false, admin2.Id)).IsFailure);
        Assert.True((await authService.DeleteUserAsync(owner.Id, admin2.Id)).IsFailure);

        // 2. Даже сам Владелец НЕ может понизить, заблокировать или удалить себя
        Assert.True((await authService.ChangeUserRoleAsync(owner.Id, SystemRole.Editor, owner.Id)).IsFailure);
        Assert.True((await authService.SetUserActiveAsync(owner.Id, false, owner.Id)).IsFailure);
        Assert.True((await authService.DeleteUserAsync(owner.Id, owner.Id)).IsFailure);

        // 3. Владелец МОЖЕТ сменить свой собственный пароль
        var ownerResetSelf = await authService.ResetPasswordAsync(owner.Id, "OwnerNewPass123!", owner.Id);
        Assert.True(ownerResetSelf.IsSuccess);
        Assert.True((await authService.AuthenticateAsync("admin", "OwnerNewPass123!")).IsSuccess);

        // 4. Владелец МОЖЕТ управлять другими администраторами (роль, пароль, блокировка, удаление)
        Assert.True((await authService.ResetPasswordAsync(admin2.Id, "Admin2NewPass!", owner.Id)).IsSuccess);
        Assert.True((await authService.SetUserActiveAsync(admin2.Id, false, owner.Id)).IsSuccess);
        Assert.True((await authService.SetUserActiveAsync(admin2.Id, true, owner.Id)).IsSuccess);
        Assert.True((await authService.ChangeUserRoleAsync(admin2.Id, SystemRole.Editor, owner.Id)).IsSuccess);
        Assert.True((await authService.DeleteUserAsync(admin2.Id, owner.Id)).IsSuccess);
        Assert.Null(await authService.GetUserByIdAsync(admin2.Id));
    }

    [Fact]
    public async Task UserAuthService_VerifyPrimaryAdminPasswordAsync_AcceptsOnlyOwnerPassword()
    {
        var config = CreateTestConfiguration();
        var authService = new UserAuthService(config, NullLogger<UserAuthService>.Instance);
        await authService.EnsureSeededAsync();

        var secondAdminRes = await authService.CreateUserAsync(
            "admin2",
            "Второй Администратор",
            "SecondAdmin123!",
            SystemRole.Administrator);
        Assert.True(secondAdminRes.IsSuccess);

        // Пароль Владельца принимается
        string? initialAdminPass = authService.TryReadInitialAdminPassword();
        Assert.False(string.IsNullOrWhiteSpace(initialAdminPass));
        Assert.True((await authService.VerifyPrimaryAdminPasswordAsync(initialAdminPass!)).IsSuccess);

        // Пароль второго администратора, неверный пароль и пустой пароль отклоняются
        Assert.True((await authService.VerifyPrimaryAdminPasswordAsync("SecondAdmin123!")).IsFailure);
        Assert.True((await authService.VerifyPrimaryAdminPasswordAsync("WrongPass!")).IsFailure);
        Assert.True((await authService.VerifyPrimaryAdminPasswordAsync(string.Empty)).IsFailure);
    }

    [Fact]
    public async Task UserAuthService_SupportsRoleChange_PasswordReset_AndAccountDeactivation()
    {
        var config = CreateTestConfiguration();
        var authService = new UserAuthService(config, NullLogger<UserAuthService>.Instance);
        await authService.EnsureSeededAsync();

        // Создаём нового пользователя в роли Guest
        var createRes = await authService.CreateUserAsync("pto_user", "Сотрудник ПТО", "InitialPass123!", SystemRole.Guest);
        Assert.True(createRes.IsSuccess);
        int userId = createRes.Value!.Id;

        // Повышаем роль до Editor
        var roleRes = await authService.ChangeUserRoleAsync(userId, SystemRole.Editor);
        Assert.True(roleRes.IsSuccess);

        var updatedUser = await authService.GetUserByIdAsync(userId);
        Assert.NotNull(updatedUser);
        Assert.Equal(SystemRole.Editor, updatedUser!.Role);

        // Сбрасываем пароль
        var resetRes = await authService.ResetPasswordAsync(userId, "NewSecurePass999!");
        Assert.True(resetRes.IsSuccess);

        // Старый пароль больше не работает, новый работает
        Assert.True((await authService.AuthenticateAsync("pto_user", "InitialPass123!")).IsFailure);
        Assert.True((await authService.AuthenticateAsync("pto_user", "NewSecurePass999!")).IsSuccess);

        // Блокируем аккаунт
        var blockRes = await authService.SetUserActiveAsync(userId, isActive: false);
        Assert.True(blockRes.IsSuccess);

        // Заблокированный пользователь не может войти даже с верным паролем (L-6: единое сообщение без раскрытия статуса УЗ)
        var blockedAuth = await authService.AuthenticateAsync("pto_user", "NewSecurePass999!");
        Assert.True(blockedAuth.IsFailure);
        Assert.Equal(UserAuthService.GenericAuthFailureMessage, blockedAuth.Error);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 5. Тесты защиты RBAC в Razor Pages (Settings & Packages — CWE-285)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task SettingsPage_MutatingHandlers_ReturnForbid_WhenCallerIsEditorOrGuest()
    {
        var config = CreateTestConfiguration();
        var backupService = new BackupService(config, NullLogger<BackupService>.Instance);
        var authService = new UserAuthService(config, NullLogger<UserAuthService>.Instance);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=True")
            .Options;
        await using var db = new AppDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var pageModel = new DocumentControl.Web.Pages.Settings.IndexModel(
            new TestOptionsSnapshot<SecurityOptions>(new SecurityOptions()),
            new TestOptionsSnapshot<FileMonitorOptions>(new FileMonitorOptions()),
            new TestOptionsSnapshot<WorkerOptions>(new WorkerOptions()),
            new TestOptionsSnapshot<StorageOptions>(new StorageOptions()),
            new TestOptionsSnapshot<StampOptions>(new StampOptions()),
            new TestOptionsSnapshot<VerifierNodesOptions>(new VerifierNodesOptions()),
            db,
            config,
            backupService,
            authService,
            null!);

        // Имитируем пользователя в роли Editor (Инженер ПТО: имеет доступ к просмотру /settings, но НЕ к изменению!)
        SetPageUser(pageModel, "engineer", RbacPolicies.RoleEditor);

        Assert.False(pageModel.IsAdmin);

        // Все мутирующие POST/GET обработчики на /settings обязаны возвращать ForbidResult (HTTP 403) для Editor
        Assert.IsType<ForbidResult>(await pageModel.OnPostSaveStampAndWorkerAsync(
            StampPositioningMode.SmartDetect, QrBadgeType.TextAndId, "DCS", 18f, 12f, "H",
            StampTargetPages.FirstOnly, "1-All", "http://localhost:5100", 5f, 5f, 10f, 10f,
            2000, 48, 500, 200, "Information", CancellationToken.None));

        Assert.IsType<ForbidResult>(await pageModel.OnPostSaveStampAsync(
            StampPositioningMode.SmartDetect, QrBadgeType.TextAndId, "DCS", 18f, 12f, "H",
            StampTargetPages.FirstOnly, "1-All", "http://localhost:5100", 5f, 5f, 10f, 10f, CancellationToken.None));

        Assert.IsType<ForbidResult>(await pageModel.OnPostSaveWorkerAsync(
            2000, 48, 500, 200, "Information", CancellationToken.None));

        Assert.IsType<ForbidResult>(await pageModel.OnPostSaveAuditSettingsAsync(
            true, true, "Day", 30, 50, CancellationToken.None));

        Assert.IsType<ForbidResult>(await pageModel.OnPostCreateBackupAsync("Unauthorized backup", "Admin123!", CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostDownloadBackupAsync("dcs_backup.zip", "Admin123!", CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostRestoreSettingsAsync("dcs_backup.zip", "Admin123!", CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostDeleteBackupAsync("dcs_backup.zip", "Admin123!", CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostToggleNodeAsync("node-1", false, CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostFullResyncNodeAsync("node-1", CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostCreateUserAsync("hacker", "Hacker", "Pass123!", SystemRole.Administrator, CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostChangeUserRoleAsync(1, SystemRole.Administrator, CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostResetUserPasswordAsync(1, "Hacked123!", CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostToggleUserActiveAsync(1, false, CancellationToken.None));
        Assert.IsType<ForbidResult>(await pageModel.OnPostDeleteUserAsync(1, CancellationToken.None));
    }

    [Fact]
    public async Task SettingsPage_BackupHandlers_RequireValidOwnerPassword_AndLogAuditOnFailure()
    {
        var config = CreateTestConfiguration();
        var backupService = new BackupService(config, NullLogger<BackupService>.Instance);
        var authService = new UserAuthService(config, NullLogger<UserAuthService>.Instance);
        await authService.EnsureSeededAsync();

        var secondAdmin = (await authService.CreateUserAsync("admin2", "Второй Админ", "SecondAdmin123!", SystemRole.Administrator)).Value!;

        var auditOptions = new UserActionsLogOptions
        {
            IsEnabled = true,
            LogAdminActions = true,
            LogDirectory = _tempDir
        };
        var auditService = DocumentControl.Infrastructure.Security.UserActionAuditService.Create(
            auditOptions, config, NullLogger<DocumentControl.Infrastructure.Security.UserActionAuditService>.Instance);

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=True")
            .Options;
        await using var db = new AppDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var pageModel = new DocumentControl.Web.Pages.Settings.IndexModel(
            new TestOptionsSnapshot<SecurityOptions>(new SecurityOptions()),
            new TestOptionsSnapshot<FileMonitorOptions>(new FileMonitorOptions()),
            new TestOptionsSnapshot<WorkerOptions>(new WorkerOptions()),
            new TestOptionsSnapshot<StorageOptions>(new StorageOptions()),
            new TestOptionsSnapshot<StampOptions>(new StampOptions()),
            new TestOptionsSnapshot<VerifierNodesOptions>(new VerifierNodesOptions()),
            db,
            config,
            backupService,
            authService,
            null!,
            new TestOptionsSnapshot<UserActionsLogOptions>(auditOptions),
            auditService);

        SetPageUser(pageModel, "admin2", RbacPolicies.RoleAdministrator, secondAdmin.Id);

        // 1. Попытка создать бэкап с паролем второго админа (не Владельца) -> отказ + ошибка + аудит
        var createDenied = await pageModel.OnPostCreateBackupAsync("Test", "SecondAdmin123!", CancellationToken.None);
        var redirectCreate = Assert.IsType<RedirectResult>(createDenied);
        Assert.Equal("/settings#backups", redirectCreate.Url);
        Assert.False(string.IsNullOrEmpty(pageModel.ErrorMessage));
        Assert.Empty(backupService.ListBackups());

        // 2. Создание бэкапа с паролем Владельца -> успех
        string? initialAdminPass = authService.TryReadInitialAdminPassword();
        Assert.False(string.IsNullOrWhiteSpace(initialAdminPass));
        pageModel.ErrorMessage = null;
        var createOk = await pageModel.OnPostCreateBackupAsync("ValidOwnerBackup", initialAdminPass!, CancellationToken.None);
        Assert.IsType<RedirectResult>(createOk);
        Assert.Null(pageModel.ErrorMessage);
        var backups = backupService.ListBackups();
        Assert.Single(backups);
        string fileName = backups[0].FileName;

        // 3. Попытка скачать / восстановить / удалить с неверным паролем -> отказ
        Assert.IsType<RedirectResult>(await pageModel.OnPostDownloadBackupAsync(fileName, "WrongPass", CancellationToken.None));
        Assert.IsType<RedirectResult>(await pageModel.OnPostRestoreSettingsAsync(fileName, "WrongPass", CancellationToken.None));
        Assert.IsType<RedirectResult>(await pageModel.OnPostDeleteBackupAsync(fileName, "WrongPass", CancellationToken.None));
        Assert.Single(backupService.ListBackups());

        // 4. Проверка, что отказы зафиксированы в журнале аудита
        var events = await auditService.GetRecentEventsAsync(50);
        Assert.Contains(events, e => e.Action == "CreateBackupDenied" && !e.Success);
        Assert.Contains(events, e => e.Action == "DownloadBackupDenied" && !e.Success);
        Assert.Contains(events, e => e.Action == "RestoreSettingsDenied" && !e.Success);
        Assert.Contains(events, e => e.Action == "DeleteBackupDenied" && !e.Success);
    }

    [Fact]
    public async Task PackagesPage_MutatingHandlers_EnforceGuestAndEditorRestrictions()
    {
        var pageModel = new DocumentControl.Web.Pages.Packages.IndexModel(null!);

        // 1. Для роли Guest все POST-обработчики возвращают ForbidResult
        SetPageUser(pageModel, "guest", RbacPolicies.RoleGuest);
        Assert.False(pageModel.CanManage);
        Assert.False(pageModel.IsAdmin);

        Assert.IsType<ForbidResult>(await pageModel.OnPostUpdatePackageNoteAsync(Guid.NewGuid(), "note", null));
        Assert.IsType<ForbidResult>(await pageModel.OnPostUpdateVersionNoteAsync(null!, 1, "note", null));
        Assert.IsType<ForbidResult>(await pageModel.OnPostCancelVersionAsync(null!, 1, "reason", null));
        Assert.IsType<ForbidResult>(await pageModel.OnPostDeleteVersionAsync(null!, 1, null));

        // 2. Для роли Editor удаление версии (OnPostDeleteVersionAsync) также запрещено (только Administrator)
        SetPageUser(pageModel, "engineer", RbacPolicies.RoleEditor);
        Assert.True(pageModel.CanManage);
        Assert.False(pageModel.IsAdmin);

        Assert.IsType<ForbidResult>(await pageModel.OnPostDeleteVersionAsync(null!, 1, null));
    }

    [Fact]
    public async Task UserActionAuditService_LogsEvents_WhenEnabled_AndRespectsAdminFilter()
    {
        string auditFile = Path.Combine(_tempDir, "user_actions.log");
        var options = new UserActionsLogOptions
        {
            IsEnabled = true,
            LogAdminActions = false, // Отключаем логирование действий администратора
            FileName = Path.GetFileName(auditFile),
            LogDirectory = _tempDir, // изолированный каталог: тест не зависит от прошлых запусков
            RollingInterval = "Day",
            RetainedFileCountLimit = 10,
            FileSizeLimitMb = 10
        };

        var config = CreateTestConfiguration();
        var auditService = DocumentControl.Infrastructure.Security.UserActionAuditService.Create(
            options,
            config,
            NullLogger<DocumentControl.Infrastructure.Security.UserActionAuditService>.Instance);

        // 1. Действие инженера (должно записаться)
        await auditService.LogAsync("engineer", RbacPolicies.RoleEditor, "CancelVersion", target: "Version #000001", details: "Revoked");

        // 2. Действие администратора (должно быть пропущено, т.к. LogAdminActions = false)
        await auditService.LogAsync("admin", RbacPolicies.RoleAdministrator, "DeleteVersion", target: "Version #000001", details: "Admin action");

        var events = await auditService.GetRecentEventsAsync(100);
        Assert.Single(events);
        Assert.Equal("engineer", events[0].Username);
        Assert.Equal("CancelVersion", events[0].Action);
        Assert.Equal("Version #000001", events[0].Target);

        // 3. Если отключить IsEnabled вообще
        options.IsEnabled = false;
        await auditService.LogAsync("engineer", RbacPolicies.RoleEditor, "UpdateNote", target: "Version #000001");
        var eventsAfterDisabled = await auditService.GetRecentEventsAsync(100);
        Assert.Single(eventsAfterDisabled);
    }

    [Fact]
    public async Task AuditPage_ReturnsForbid_ForGuest_AndAllowsEditorAndAdmin()
    {
        var options = new UserActionsLogOptions { IsEnabled = true, LogDirectory = _tempDir };
        var config = CreateTestConfiguration();
        var auditService = DocumentControl.Infrastructure.Security.UserActionAuditService.Create(
            options,
            config,
            NullLogger<DocumentControl.Infrastructure.Security.UserActionAuditService>.Instance);

        await auditService.LogAsync("engineer", RbacPolicies.RoleEditor, "CancelVersion", target: "Version #000001");

        var pageModel = new DocumentControl.Web.Pages.Audit.IndexModel(auditService);

        // Гость получает HTTP 403 Forbid
        SetPageUser(pageModel, "guest", RbacPolicies.RoleGuest);
        var guestResult = await pageModel.OnGetAsync(CancellationToken.None);
        Assert.IsType<ForbidResult>(guestResult);
        Assert.IsType<ForbidResult>(pageModel.OnGetDownloadLog());

        // Редактор (Инженер ПТО) успешно видит журнал
        SetPageUser(pageModel, "engineer", RbacPolicies.RoleEditor);
        var editorResult = await pageModel.OnGetAsync(CancellationToken.None);
        Assert.IsType<PageResult>(editorResult);
        Assert.NotEmpty(pageModel.Events);

        // Администратор успешно видит журнал
        SetPageUser(pageModel, "admin", RbacPolicies.RoleAdministrator);
        var adminResult = await pageModel.OnGetAsync(CancellationToken.None);
        Assert.IsType<PageResult>(adminResult);
    }

    private static void SetPageUser(PageModel pageModel, string username, string role, int? userId = null)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, username),
            new(ClaimTypes.Role, role)
        };
        if (userId.HasValue)
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestCookie"));
        pageModel.PageContext = new PageContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = principal
            }
        };
    }

    private sealed class TestOptionsSnapshot<T> : IOptionsSnapshot<T> where T : class
    {
        public TestOptionsSnapshot(T value) => Value = value;
        public T Value { get; }
        public T Get(string? name) => Value;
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
