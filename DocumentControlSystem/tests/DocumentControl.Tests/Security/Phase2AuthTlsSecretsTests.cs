using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using DocumentControl.Application.Options;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Infrastructure.Services;
using DocumentControl.Web;
using DocumentControl.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DocumentControl.Tests.Security;

public sealed class Phase2AuthTlsSecretsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase2AuthTlsSecretsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dcs_phase2_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "document_control.db");
    }

    private IConfiguration BuildConfig(Dictionary<string, string?>? extra = null)
    {
        var dict = new Dictionary<string, string?>
        {
            ["Database:Path"] = _dbPath,
            ["Backup:Directory"] = Path.Combine(_tempDir, "backups")
        };
        if (extra is not null)
        {
            foreach (var kv in extra)
                dict[kv.Key] = kv.Value;
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(dict)
            .Build();
    }

    [Fact]
    public async Task H2_FreshSeeding_CreatesRandomBootstrapPassword_AndClearsCredentialsOnChange()
    {
        var auth = new UserAuthService(BuildConfig(), NullLogger<UserAuthService>.Instance);
        await auth.EnsureSeededAsync();

        // Стандартный пароль Admin123! больше не используется при первичном сидинге
        Assert.True((await auth.AuthenticateAsync("admin", "Admin123!", "10.1.1.1")).IsFailure);

        string? initialPassword = auth.TryReadInitialAdminPassword();
        Assert.False(string.IsNullOrWhiteSpace(initialPassword));
        Assert.Equal(16, initialPassword!.Length);

        string credsPath = Path.Combine(_tempDir, "initial_admin_credentials.txt");
        Assert.True(File.Exists(credsPath));
        KeyPermissionValidator.Validate(credsPath);

        var loginResult = await auth.AuthenticateAsync("admin", initialPassword, "10.1.1.1");
        Assert.True(loginResult.IsSuccess);
        var admin = loginResult.Value!;
        Assert.True(admin.MustChangePassword);
        Assert.False(string.IsNullOrWhiteSpace(admin.SecurityStamp));

        // Запрещён повтор старого пароля и "Admin123!"
        Assert.True((await auth.ChangePasswordAsync(admin.Id, initialPassword, initialPassword)).IsFailure);
        Assert.True((await auth.ChangePasswordAsync(admin.Id, initialPassword, "Admin123!")).IsFailure);
        Assert.True((await auth.ChangePasswordAsync(admin.Id, "WrongCurrent!", "NewStrongPass!123")).IsFailure);

        string oldStamp = admin.SecurityStamp;
        var changeResult = await auth.ChangePasswordAsync(admin.Id, initialPassword, "NewStrongPass!123");
        Assert.True(changeResult.IsSuccess);

        // Файл первичных учётных данных удалён, MustChangePassword сброшен, SecurityStamp обновлён
        Assert.False(File.Exists(credsPath));
        Assert.Null(auth.TryReadInitialAdminPassword());

        var updated = await auth.GetUserByIdAsync(admin.Id);
        Assert.NotNull(updated);
        Assert.False(updated!.MustChangePassword);
        Assert.NotEqual(oldStamp, updated.SecurityStamp);
        Assert.True((await auth.AuthenticateAsync("admin", "NewStrongPass!123", "10.1.1.1")).IsSuccess);
    }

    [Fact]
    public async Task H2_LegacyDatabaseMigration_SetsMustChangeOnlyForDefaultAdmin123_AndPopulatesSecurityStamps()
    {
        // Создаём legacy-таблицу Users без колонок MustChangePassword и SecurityStamp
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Users (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    DisplayName TEXT NOT NULL,
                    PasswordHash TEXT NOT NULL,
                    Role INTEGER NOT NULL,
                    IsActive INTEGER NOT NULL DEFAULT 1,
                    CreatedAt TEXT NOT NULL,
                    LastLoginAt TEXT NULL
                );
                INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt)
                VALUES ('admin', 'Админ', @AdminHash, 2, 1, @Now);
                INSERT INTO Users (Username, DisplayName, PasswordHash, Role, IsActive, CreatedAt)
                VALUES ('editor1', 'Редактор', @EditorHash, 1, 1, @Now);
                """;
            cmd.Parameters.AddWithValue("@AdminHash", UserAuthService.HashPassword("Admin123!"));
            cmd.Parameters.AddWithValue("@EditorHash", UserAuthService.HashPassword("CustomPass123!"));
            cmd.Parameters.AddWithValue("@Now", DateTime.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync();
        }

        var auth = new UserAuthService(BuildConfig(), NullLogger<UserAuthService>.Instance);
        await auth.EnsureSeededAsync();

        var admin = await auth.GetUserByUsernameAsync("admin");
        var editor = await auth.GetUserByUsernameAsync("editor1");

        Assert.NotNull(admin);
        Assert.NotNull(editor);
        Assert.True(admin!.MustChangePassword);
        Assert.False(editor!.MustChangePassword);
        Assert.False(string.IsNullOrWhiteSpace(admin.SecurityStamp));
        Assert.False(string.IsNullOrWhiteSpace(editor.SecurityStamp));
        Assert.NotEqual(admin.SecurityStamp, editor.SecurityStamp);

        // Повторный вызов идемпотентен и не сбрасывает SecurityStamp
        string stampBefore = admin.SecurityStamp;
        await auth.EnsureSeededAsync();
        var adminAfter = await auth.GetUserByUsernameAsync("admin");
        Assert.Equal(stampBefore, adminAfter!.SecurityStamp);
    }

    [Fact]
    public async Task M1_SecurityStampRotatesAndInvalidatesCache_OnRolePasswordActiveAndDelete()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 });
        var auth = new UserAuthService(BuildConfig(), NullLogger<UserAuthService>.Instance, cache);
        await auth.EnsureSeededAsync();

        var user = (await auth.CreateUserAsync("stamp_user", "User", "Pass123!", SystemRole.Guest)).Value!;
        string cacheKey = UserAuthService.GetValidationCacheKey(user.Id);

        void PopulateCache() => cache.Set(cacheKey, user, new MemoryCacheEntryOptions { Size = 1 });

        // 1. ChangeUserRoleAsync
        PopulateCache();
        Assert.True((await auth.ChangeUserRoleAsync(user.Id, SystemRole.Editor)).IsSuccess);
        Assert.False(cache.TryGetValue(cacheKey, out _));
        var afterRole = await auth.GetUserByIdAsync(user.Id);
        Assert.NotEqual(user.SecurityStamp, afterRole!.SecurityStamp);

        // 2. ResetPasswordAsync
        PopulateCache();
        Assert.True((await auth.ResetPasswordAsync(user.Id, "NewPass456!")).IsSuccess);
        Assert.False(cache.TryGetValue(cacheKey, out _));
        var afterReset = await auth.GetUserByIdAsync(user.Id);
        Assert.NotEqual(afterRole.SecurityStamp, afterReset!.SecurityStamp);

        // 3. SetUserActiveAsync
        PopulateCache();
        Assert.True((await auth.SetUserActiveAsync(user.Id, isActive: false)).IsSuccess);
        Assert.False(cache.TryGetValue(cacheKey, out _));
        var afterDeactivate = await auth.GetUserByIdAsync(user.Id);
        Assert.NotEqual(afterReset.SecurityStamp, afterDeactivate!.SecurityStamp);

        // 4. DeleteUserAsync
        PopulateCache();
        Assert.True((await auth.DeleteUserAsync(user.Id)).IsSuccess);
        Assert.False(cache.TryGetValue(cacheKey, out _));
    }

    [Fact]
    public async Task M3_L6_LockoutIsScopedByUsernameAndIp_AndDeactivatedOrUnknownReturnGenericMessage()
    {
        var auth = new UserAuthService(BuildConfig(), NullLogger<UserAuthService>.Instance);
        await auth.EnsureSeededAsync();

        var activeUser = (await auth.CreateUserAsync("lock_test_user", "Active", "CorrectPass1!", SystemRole.Editor)).Value!;
        var disabledUser = (await auth.CreateUserAsync("disabled_test_user", "Disabled", "DisabledPass1!", SystemRole.Editor)).Value!;
        await auth.SetUserActiveAsync(disabledUser.Id, false);

        // 1. L-6: единое сообщение для неизвестного логина, неверного пароля и заблокированной УЗ
        var unknownRes = await auth.AuthenticateAsync("no_such_user_" + Guid.NewGuid().ToString("N"), "Whatever123!", "192.168.50.1");
        var wrongPassRes = await auth.AuthenticateAsync(activeUser.Username, "WrongPass!", "192.168.50.2");
        var disabledRes = await auth.AuthenticateAsync(disabledUser.Username, "DisabledPass1!", "192.168.50.3");

        Assert.Equal(UserAuthService.GenericAuthFailureMessage, unknownRes.Error);
        Assert.Equal(UserAuthService.GenericAuthFailureMessage, wrongPassRes.Error);
        Assert.Equal(UserAuthService.GenericAuthFailureMessage, disabledRes.Error);

        // 2. M-3: 5 неудачных попыток с одного IP блокируют пару (user|ip1), но не мешают входу с ip2
        string attackerIp = "198.51.100.10";
        string legitimateIp = "198.51.100.20";
        for (int i = 0; i < 5; i++)
        {
            var fail = await auth.AuthenticateAsync(activeUser.Username, "BadPass!", attackerIp);
            Assert.True(fail.IsFailure);
        }

        var lockedAttempt = await auth.AuthenticateAsync(activeUser.Username, "CorrectPass1!", attackerIp);
        Assert.True(lockedAttempt.IsFailure);
        Assert.Contains("Слишком много неудачных попыток", lockedAttempt.Error);

        var legitAttempt = await auth.AuthenticateAsync(activeUser.Username, "CorrectPass1!", legitimateIp);
        Assert.True(legitAttempt.IsSuccess);
    }

    [Fact]
    public void M3_PanelConnectedClients_EnforcesTtlAndMaxLimit()
    {
        var clients = new ConcurrentDictionary<string, DateTime>();
        DateTime baseTime = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);
        long lastCleanup = baseTime.Ticks;

        // Заполняем 5000 старых записей (старше 10 минут)
        for (int i = 0; i < WebSecurityStartup.MaxPanelConnectedClients; i++)
        {
            clients[$"10.0.{i / 256}.{i % 256}"] = baseTime.AddMinutes(-15);
        }

        WebSecurityStartup.TrackPanelClientConnection(clients, "192.168.1.10", baseTime, ref lastCleanup);
        Assert.Single(clients);
        Assert.True(clients.ContainsKey("192.168.1.10"));

        // Заполняем 5000 свежих записей и добавляем ещё 5 — размер не должен превышать лимит
        for (int i = 0; i < WebSecurityStartup.MaxPanelConnectedClients; i++)
        {
            clients[$"172.16.{i / 256}.{i % 256}"] = baseTime.AddSeconds(-i % 60);
        }

        WebSecurityStartup.TrackPanelClientConnection(clients, "192.168.1.99", baseTime, ref lastCleanup);
        Assert.True(clients.Count <= WebSecurityStartup.MaxPanelConnectedClients);
        Assert.True(clients.ContainsKey("192.168.1.99"));
    }

    [Fact]
    public void M2_L8_SecurityOptionsDefaults_ForwardedHeaders_AndClientIpIgnoreRawHeader()
    {
        var secOpts = new SecurityOptions();
        Assert.False(secOpts.AllowInsecureHttp);
        Assert.Empty(secOpts.TrustedProxies);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:TrustedProxies:0"] = "10.10.0.5",
                ["Security:TrustedProxies:1"] = "172.16.0.0/12",
                ["Security:TrustedProxies:2"] = "10.0.0.0/99",
                ["Security:TrustedProxies:3"] = "10.0.0.0/-1",
                ["Security:TrustedProxies:4"] = "::1/129",
                ["Security:TrustedProxies:5"] = "not-an-ip"
            })
            .Build();

        var forwardedOpts = WebSecurityStartup.BuildForwardedHeadersOptions(config);
        Assert.Contains(IPAddress.Parse("10.10.0.5"), forwardedOpts.KnownProxies);
        Assert.Contains(
            forwardedOpts.KnownNetworks,
            n => n.Prefix.Equals(IPAddress.Parse("172.16.0.0")) && n.PrefixLength == 12);
        Assert.DoesNotContain(
            forwardedOpts.KnownNetworks,
            n => n.Prefix.Equals(IPAddress.Parse("10.0.0.0")));

        // GetClientIpAddress обязан игнорировать сырой X-Forwarded-For и читать RemoteIpAddress
        var ctx = new DefaultHttpContext();
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.5");
        ctx.Request.Headers["X-Forwarded-For"] = "1.2.3.4";
        Assert.Equal("203.0.113.5", WebSecurityStartup.GetClientIpAddress(ctx));
    }

    [Fact]
    public void M2_ConfigureKestrelTls_FailFastInProduction_UnlessAllowInsecureHttp()
    {
        string missingCertPath = Path.Combine(_tempDir, "missing.pfx");

        // 1. Production + AllowInsecureHttp=false + https:// + missing cert -> Fail-Fast FileNotFoundException
        var prodBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = _tempDir
        });
        prodBuilder.Configuration["Tls:CertPath"] = missingCertPath;
        prodBuilder.Configuration["Security:AllowInsecureHttp"] = "false";

        var state1 = new NetworkBindingState { ConfiguredUrls = "https://localhost:5001" };
        Assert.Throws<FileNotFoundException>(() =>
            WebSecurityStartup.ConfigureKestrelTlsAndResolveUrls(prodBuilder, ["https://localhost:5001"], state1, allowInsecureHttp: false));

        // 2. Production + AllowInsecureHttp=false + corrupt cert -> Fail-Fast InvalidOperationException
        string corruptCertPath = Path.Combine(_tempDir, "corrupt.pfx");
        File.WriteAllBytes(corruptCertPath, Encoding.UTF8.GetBytes("NOT_A_PFX_FILE"));
        var prodCorruptBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = _tempDir
        });
        prodCorruptBuilder.Configuration["Tls:CertPath"] = corruptCertPath;
        var state2 = new NetworkBindingState { ConfiguredUrls = "https://localhost:5001" };
        Assert.Throws<InvalidOperationException>(() =>
            WebSecurityStartup.ConfigureKestrelTlsAndResolveUrls(prodCorruptBuilder, ["https://localhost:5001"], state2, allowInsecureHttp: false));

        // 3. Production + AllowInsecureHttp=true -> fallback to HTTP allowed
        var allowHttpBuilder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Production,
            ContentRootPath = _tempDir
        });
        allowHttpBuilder.Configuration["Tls:CertPath"] = missingCertPath;
        var state3 = new NetworkBindingState { ConfiguredUrls = "https://localhost:5001" };
        string[] resolved = WebSecurityStartup.ConfigureKestrelTlsAndResolveUrls(allowHttpBuilder, ["https://localhost:5001"], state3, allowInsecureHttp: true);
        Assert.Equal(["http://localhost:5001"], resolved);
        Assert.True(state3.IsFallbackActive);
    }

    [Fact]
    public void M11_Ed25519KeyProvider_CreatesKeyAtomicallyWithStrictPermissions()
    {
        string keyDir = Path.Combine(_tempDir, "atomic_keys");
        string keyPath = Path.Combine(keyDir, "dcs_master.key");

        var provider = new Ed25519KeyProvider(keyPath);
        Assert.Equal(32, provider.GetPrivateKeyBytes().Length);
        KeyPermissionValidator.Validate(keyPath);

        string dpDir = Path.Combine(_tempDir, "dp_keys");
        KeyPermissionValidator.EnsureSecureDirectory(dpDir);
        Assert.True(Directory.Exists(dpDir));
    }

    [Fact]
    public async Task L5_BackupService_UsesProtectedDataTempBackup_AndEnforcesStreamByteLimitWithoutTrustingHeader()
    {
        string backupDir = Path.Combine(_tempDir, "backups");
        Directory.CreateDirectory(backupDir);
        string webSettingsPath = Path.Combine(_tempDir, "web_appsettings.json");
        await File.WriteAllTextAsync(webSettingsPath, """{"Test": true}""");

        // Создаём БД для бэкапа
        await using (var conn = new SqliteConnection($"Data Source={_dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE Packages (PackageId TEXT PRIMARY KEY); CREATE TABLE Versions (Id INTEGER PRIMARY KEY);";
            await cmd.ExecuteNonQueryAsync();
        }

        var backupService = new BackupService(
            BuildConfig(new Dictionary<string, string?>
            {
                ["Backup:WebAppSettingsPath"] = webSettingsPath
            }),
            NullLogger<BackupService>.Instance);

        var createRes = await backupService.CreateBackupAsync("L5Test");
        Assert.True(createRes.IsSuccess);

        // Временные подпапки внутри Data/temp_backup очищены в finally
        string tempBackupRoot = Path.Combine(_tempDir, "temp_backup");
        Assert.True(Directory.Exists(tempBackupRoot));
        Assert.Empty(Directory.GetDirectories(tempBackupRoot));

        // 1. Проверка потокового лимита (6 МБ > 5 МБ) при распаковке конфигурации
        string bombZipPath = Path.Combine(backupDir, "oversized_config.zip");
        using (var fs = new FileStream(bombZipPath, FileMode.Create))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("web_appsettings.json", CompressionLevel.Optimal);
            await using var entryStream = entry.Open();
            string hugeJson = "{\"pad\":\"" + new string('A', 6 * 1024 * 1024) + "\"}";
            await entryStream.WriteAsync(Encoding.UTF8.GetBytes(hugeJson));
        }

        var restoreBombRes = await backupService.RestoreSettingsFromBackupAsync("oversized_config.zip");
        Assert.True(restoreBombRes.IsFailure);
        Assert.Contains("превышает допустимый размер", restoreBombRes.Error);

        // 2. Проверка подсчёта реально прочитанных байтов (даже если тест читает с меньшим лимитом, не завися от entry.Length)
        using (var fs = new FileStream(bombZipPath, FileMode.Open, FileAccess.Read))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Read))
        {
            var entry = zip.GetEntry("web_appsettings.json")!;
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                BackupService.ReadEntryBytesWithLimitAsync(entry, 1024));
        }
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
