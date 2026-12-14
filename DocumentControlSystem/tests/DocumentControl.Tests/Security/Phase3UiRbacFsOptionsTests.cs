using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.DTOs;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Security;
using DocumentControl.Application.Services;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.FileSystem;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Infrastructure.Services;
using DocumentControl.Tests.Harness;
using DocumentControl.Web.Hubs;
using DocumentControl.Web.Pages;
using DocumentControl.Web.Services;
using DocumentControl.Worker.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DocumentControl.Tests.Security;

public sealed class Phase3UiRbacFsOptionsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public Phase3UiRbacFsOptionsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dcs_phase3_tests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "phase3_test.db");
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 1. M-4 / M-5: Audit log default, sanitization, and Editor vs Admin RBAC
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void UserActionsLogOptions_DefaultsToEnabled_AndAppsettingsRemoveTestFolder()
    {
        var defaults = new UserActionsLogOptions();
        Assert.True(defaults.IsEnabled);

        string webRoot = FindWebProjectDir();
        string workerRoot = FindWorkerProjectDir();

        string webAppSettings = File.ReadAllText(Path.Combine(webRoot, "appsettings.json"));
        string workerAppSettings = File.ReadAllText(Path.Combine(workerRoot, "appsettings.json"));

        Assert.DoesNotContain(@"C:\\TestFolder", webAppSettings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\TestFolder", webAppSettings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\\TestFolder", workerAppSettings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"C:\TestFolder", workerAppSettings, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(webAppSettings);
        Assert.True(doc.RootElement.TryGetProperty("UserActionsLog", out var auditSection));
        Assert.True(auditSection.GetProperty("IsEnabled").GetBoolean());
    }

    [Fact]
    public async Task UserActionAuditService_SanitizesAllFields_AgainstLogInjection_WithoutBreakingParser()
    {
        var options = new UserActionsLogOptions
        {
            IsEnabled = true,
            LogAdminActions = true,
            LogDirectory = _tempDir,
            FileName = "user_actions.log"
        };

        var config = new ConfigurationBuilder().Build();
        var auditService = UserActionAuditService.Create(
            options,
            config,
            NullLogger<UserActionAuditService>.Instance);

        await auditService.LogAsync(
            username: "bad\r\nuser' Role='Administrator",
            role: "Editor\n\x07' Action='CreateUser",
            action: "Cancel\rVersion\0' Target='X",
            target: "C:\\Data\\folder'\r\n[2026-01-01] [SUCCESS] User='forged' Role='Administrator'",
            details: "detail\twith\nnewline\x1F and 'quotes'",
            ipAddress: "10.0.0.1\r\n' Details='spoof",
            success: true);

        string logContent = await File.ReadAllTextAsync(auditService.LogFilePath);
        string[] lines = logContent.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);

        string line = lines[0];
        Assert.Contains("\\'", line);
        Assert.DoesNotContain('\0', line);
        Assert.DoesNotContain('\x07', line);
        Assert.DoesNotContain('\t', line);

        var events = await auditService.GetRecentEventsAsync(10);
        Assert.Single(events);
        Assert.DoesNotContain(events, e => e.Username == "forged");
        Assert.StartsWith("baduser", events[0].Username);
        Assert.StartsWith("Editor", events[0].Role);
    }

    [Fact]
    public async Task AuditPage_EditorCannotDownloadLog_AndCannotSeeAdminEvents()
    {
        var options = new UserActionsLogOptions
        {
            IsEnabled = true,
            LogAdminActions = true,
            LogDirectory = _tempDir,
            FileName = "user_actions.log"
        };
        var config = new ConfigurationBuilder().Build();
        var auditService = UserActionAuditService.Create(
            options,
            config,
            NullLogger<UserActionAuditService>.Instance);

        await auditService.LogAsync("editor1", RbacPolicies.RoleEditor, "RegisterPackage", target: "Pkg-A");
        await auditService.LogAsync("editor1", RbacPolicies.RoleEditor, "CancelVersion", target: "Ver-1");
        await auditService.LogAsync("admin", RbacPolicies.RoleAdministrator, "CreateUser", target: "new_user");
        await auditService.LogAsync("admin", RbacPolicies.RoleAdministrator, "CreateBackup", target: "backup.zip");
        await auditService.LogAsync("admin", RbacPolicies.RoleAdministrator, "EnableNode", target: "node-1");
        await auditService.LogAsync("admin", RbacPolicies.RoleAdministrator, "Login", details: "Admin login");
        // Even if an admin action name was somehow recorded with Editor role, server filter blocks it
        await auditService.LogAsync("rogue_editor", RbacPolicies.RoleEditor, "CreateUser", target: "escalated");

        var pageModel = new DocumentControl.Web.Pages.Audit.IndexModel(auditService);

        // 1. Editor: OnGetDownloadLog -> 403 Forbid
        SetPageUser(pageModel, "editor1", RbacPolicies.RoleEditor);
        Assert.IsType<ForbidResult>(pageModel.OnGetDownloadLog());

        // 2. Editor: OnGetAsync -> only non-admin, non-admin-action events
        var editorGet = await pageModel.OnGetAsync(CancellationToken.None);
        Assert.IsType<PageResult>(editorGet);
        Assert.Equal(2, pageModel.Events.Count);
        Assert.All(pageModel.Events, ev =>
        {
            Assert.False(string.Equals(RbacPolicies.RoleAdministrator, ev.Role, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(ev.Action, new[] { "CreateUser", "CreateBackup", "EnableNode" });
        });

        // 3. Administrator: OnGetDownloadLog -> PhysicalFileResult, OnGetAsync -> sees all 7 events
        SetPageUser(pageModel, "admin", RbacPolicies.RoleAdministrator);
        Assert.IsType<PhysicalFileResult>(pageModel.OnGetDownloadLog());
        var adminGet = await pageModel.OnGetAsync(CancellationToken.None);
        Assert.IsType<PageResult>(adminGet);
        Assert.Equal(7, pageModel.Events.Count);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 2. M-5: Settings page hides infrastructure paths, DB path, keys & node URLs from Editor
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public async Task SettingsPage_HidesPathsKeysUrlsAndNodeDetails_ForEditor_ShowsForAdmin()
    {
        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={_dbPath};Mode=ReadWriteCreate;Cache=Default;Pooling=True")
            .Options;
        await using var db = new AppDbContext(dbOptions);
        await db.Database.EnsureCreatedAsync();

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = @"C:\Secret\Data\document_control.db",
                ["Security:Ed25519:PrivateKeyPath"] = @"C:\Secret\Keys\dcs_master.key",
                ["Urls"] = "https://10.99.88.77:5443",
                ["Backup:Directory"] = Path.Combine(_tempDir, "backups")
            })
            .Build();

        var backupService = new BackupService(config, NullLogger<BackupService>.Instance);
        var authService = new UserAuthService(config, NullLogger<UserAuthService>.Instance);

        var secOpts = new TestOptionsSnapshot<SecurityOptions>(new SecurityOptions
        {
            AllowedRoots = [@"C:\Secret\Watch"]
        });
        var monOpts = new TestOptionsSnapshot<FileMonitorOptions>(new FileMonitorOptions
        {
            WatchPath = @"C:\Secret\Watch"
        });
        var storageOpts = new TestOptionsSnapshot<StorageOptions>(new StorageOptions
        {
            SourceRoot = @"C:\Secret\Source",
            OutputRoot = @"C:\Secret\Output"
        });
        var nodesOpts = new TestOptionsSnapshot<VerifierNodesOptions>(new VerifierNodesOptions
        {
            VerifierNodes =
            [
                new VerifierNodeConfig
                {
                    Id = "edge-secret-id",
                    Name = "Стройплощадка-1",
                    BaseUrl = "https://edge1.internal:8443",
                    RouteToken = "secret-route-tok",
                    HealthRouteToken = "secret-health-tok",
                    IsEnabled = true
                }
            ]
        });

        var pageModel = new DocumentControl.Web.Pages.Settings.IndexModel(
            secOpts,
            monOpts,
            new TestOptionsSnapshot<WorkerOptions>(new WorkerOptions()),
            storageOpts,
            new TestOptionsSnapshot<StampOptions>(new StampOptions()),
            nodesOpts,
            db,
            config,
            backupService,
            authService,
            null!);

        // Editor: infrastructure fields must be empty and nodes must only expose Name + IsEnabled
        SetPageUser(pageModel, "editor1", RbacPolicies.RoleEditor);
        await pageModel.OnGetAsync(CancellationToken.None);

        Assert.Equal(string.Empty, pageModel.DatabasePath);
        Assert.Equal(string.Empty, pageModel.PrivateKeyPath);
        Assert.Equal(string.Empty, pageModel.ConfiguredUrls);
        Assert.Equal(string.Empty, pageModel.FileMonitor.WatchPath);
        Assert.Equal(string.Empty, pageModel.Storage.OutputRoot);
        Assert.Equal(string.Empty, pageModel.Storage.SourceRoot);
        Assert.Equal(string.Empty, pageModel.EffectiveSourceRoot);
        Assert.Equal(string.Empty, pageModel.BackupDirectory);
        Assert.Empty(pageModel.Security.AllowedRoots);

        var editorNode = Assert.Single(pageModel.Nodes);
        Assert.Equal("Стройплощадка-1", editorNode.Name);
        Assert.True(editorNode.IsEnabled);
        Assert.Equal(string.Empty, editorNode.BaseUrl);
        Assert.Equal(string.Empty, editorNode.Id);
        Assert.Equal(string.Empty, editorNode.RouteToken);
        Assert.Equal(string.Empty, editorNode.HealthRouteToken);
        Assert.IsType<ForbidResult>(pageModel.OnGetResyncStatusAsync());

        // Administrator: sees full paths, URLs, and node details
        SetPageUser(pageModel, "admin", RbacPolicies.RoleAdministrator);
        await pageModel.OnGetAsync(CancellationToken.None);

        Assert.Equal(@"C:\Secret\Data\document_control.db", pageModel.DatabasePath);
        Assert.Equal(@"C:\Secret\Keys\dcs_master.key", pageModel.PrivateKeyPath);
        Assert.Equal("https://10.99.88.77:5443", pageModel.ConfiguredUrls);
        Assert.Equal(@"C:\Secret\Watch", pageModel.FileMonitor.WatchPath);
        Assert.Equal(@"C:\Secret\Output", pageModel.Storage.OutputRoot);
        var adminNode = Assert.Single(pageModel.Nodes);
        Assert.Equal("https://edge1.internal:8443", adminNode.BaseUrl);
        Assert.Equal("edge-secret-id", adminNode.Id);

        // Verify Settings/Index.cshtml contains restart notice banner
        string settingsCshtml = File.ReadAllText(Path.Combine(FindWebProjectDir(), "Pages", "Settings", "Index.cshtml"));
        Assert.Contains("Изменение параметров сети, TLS и пути к БД вступает в силу после перезапуска служб", settingsCshtml);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 3. M-5: Anonymous layout for /Error & /Account/AccessDenied + SignalR RBAC groups
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void AnonymousPages_UseMinimalAnonymousLayout_AndLayoutHidesInfraWhenUnauthenticated()
    {
        string webRoot = FindWebProjectDir();
        string anonLayoutPath = Path.Combine(webRoot, "Pages", "Shared", "_AnonymousLayout.cshtml");
        string mainLayoutPath = Path.Combine(webRoot, "Pages", "Shared", "_Layout.cshtml");
        string errorCshtmlPath = Path.Combine(webRoot, "Pages", "Error.cshtml");
        string accessDeniedPath = Path.Combine(webRoot, "Pages", "Account", "AccessDenied.cshtml");

        Assert.True(File.Exists(anonLayoutPath));
        string anonLayout = File.ReadAllText(anonLayoutPath);
        string mainLayout = File.ReadAllText(mainLayoutPath);
        string errorCshtml = File.ReadAllText(errorCshtmlPath);
        string accessDeniedCshtml = File.ReadAllText(accessDeniedPath);

        Assert.Contains("Layout = \"_AnonymousLayout\"", errorCshtml);
        Assert.Contains("Layout = \"_AnonymousLayout\"", accessDeniedCshtml);

        // Minimal anonymous layout must not inject or render infrastructure status / paths / nodes
        Assert.DoesNotContain("FileMonitor", anonLayout);
        Assert.DoesNotContain("OutputStorage", anonLayout);
        Assert.DoesNotContain("NodeHealthMonitor", anonLayout);
        Assert.DoesNotContain("nodes-status-pill", anonLayout);
        Assert.DoesNotContain("monitor-status-pill", anonLayout);
        Assert.DoesNotContain("output-status-pill", anonLayout);

        // Main _Layout must guard sidebar-footer behind isAuthenticated and node URLs/IDs behind isAdmin
        Assert.Contains("@if (isAuthenticated)", mainLayout);
        Assert.Contains("else if (isAdmin)", mainLayout);

        // ErrorModel works cleanly for anonymous user without leaking paths
        var errorModel = new ErrorModel();
        errorModel.PageContext = new PageContext
        {
            HttpContext = new DefaultHttpContext()
        };
        errorModel.OnGet();
        Assert.False(string.IsNullOrEmpty(errorModel.RequestId));
    }

    [Fact]
    public async Task NotificationHub_AssignsGroups_AndRedactsPathsErrorsAndNodeUrlsForNonAdmins()
    {
        var workerStatus = new StubWorkerStatusService { IsWorkerAlive = false, StuckQueueCount = 2 };
        var fileMonitor = new StubFileMonitorService
        {
            ConnectionStatus = StorageConnectionStatus.Disconnected,
            IsRunning = false,
            WatchPath = @"\\fileserver\secret\watch",
            LastErrorMessage = @"SMB access denied on \\fileserver\secret"
        };
        var outputStorage = new StubOutputStorageService
        {
            IsConfigured = true,
            ConnectionStatus = StorageConnectionStatus.Disconnected,
            OutputRoot = @"\\fileserver\secret\output",
            SourceRoot = @"\\fileserver\secret\source",
            LastErrorMessage = "Network path not found"
        };
        var nodeHealth = new StubNodeHealthMonitorService(new NodesHealthSummary
        {
            TotalConfigured = 1,
            ActiveCount = 1,
            OnlineCount = 0,
            OfflineCount = 1,
            Nodes =
            [
                new NodeHealthItem
                {
                    Id = "node-secret-id",
                    Name = "DMZ-Node-1",
                    BaseUrl = "https://10.10.10.50:8443",
                    IsEnabled = true,
                    IsOnline = false,
                    LatencyMs = 42,
                    ErrorMessage = "Connection refused 10.10.10.50:8443"
                }
            ]
        });

        // Test Editor connection (NonAdmin)
        var editorHub = new NotificationHub(workerStatus, fileMonitor, outputStorage, NullLogger<NotificationHub>.Instance, nodeHealth);
        var editorClients = new CapturingHubClients();
        var editorGroups = new CapturingGroupManager();
        editorHub.Clients = editorClients;
        editorHub.Groups = editorGroups;
        editorHub.Context = CreateHubContext("conn-editor", "editor1", RbacPolicies.RoleEditor, IPAddress.Parse("192.168.1.50"));

        await editorHub.OnConnectedAsync();

        Assert.Contains(NotificationHub.NonAdminsGroup, editorGroups.AddedGroups);
        Assert.Contains(NotificationHub.DocumentManagersGroup, editorGroups.AddedGroups);
        Assert.DoesNotContain(NotificationHub.AdminsGroup, editorGroups.AddedGroups);

        string editorJson = JsonSerializer.Serialize(editorClients.CallerProxy.SentEvents);
        Assert.DoesNotContain(@"fileserver", editorJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10.10.10.50", editorJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("node-secret-id", editorJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SMB access denied", editorJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DMZ-Node-1", editorJson);

        var editorNodePayload = Assert.Single(editorClients.CallerProxy.SentEvents, e => e.Method == NotificationHub.NodeHealthChanged);
        var redactedSummary = Assert.IsType<NotificationHub.RedactedNodesHealthSummary>(editorNodePayload.Args[0]);
        var redactedNode = Assert.Single(redactedSummary.Nodes);
        Assert.Equal("DMZ-Node-1", redactedNode.NodeName);
        Assert.False(redactedNode.IsOnline);

        // Storage/OutputStorage SystemAlerts with paths must NOT be sent to Editor
        Assert.DoesNotContain(editorClients.CallerProxy.SentEvents, e =>
            e.Method == NotificationHub.SystemAlert &&
            JsonSerializer.Serialize(e.Args[0]).Contains("Storage", StringComparison.OrdinalIgnoreCase));

        // Test Admin connection
        var adminHub = new NotificationHub(workerStatus, fileMonitor, outputStorage, NullLogger<NotificationHub>.Instance, nodeHealth);
        var adminClients = new CapturingHubClients();
        var adminGroups = new CapturingGroupManager();
        adminHub.Clients = adminClients;
        adminHub.Groups = adminGroups;
        adminHub.Context = CreateHubContext("conn-admin", "admin", RbacPolicies.RoleAdministrator, IPAddress.Parse("192.168.1.10"));

        await adminHub.OnConnectedAsync();

        Assert.Contains(NotificationHub.AdminsGroup, adminGroups.AddedGroups);
        Assert.DoesNotContain(NotificationHub.NonAdminsGroup, adminGroups.AddedGroups);

        string adminJson = JsonSerializer.Serialize(adminClients.CallerProxy.SentEvents);
        Assert.Contains("fileserver", adminJson);
        Assert.Contains("https://10.10.10.50:8443", adminJson);
        Assert.Contains("node-secret-id", adminJson);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 4. M-6: PathValidatorService symlinks / NTFS junctions & auto-AllowedRoots
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void PathValidator_AutoIncludesConfiguredWatchSourceAndOutputRoots_ForUpgradeCompatibility()
    {
        string watchDir = Path.Combine(_tempDir, "WatchRoot");
        string sourceDir = Path.Combine(_tempDir, "SourceRoot");
        string outputDir = Path.Combine(_tempDir, "OutputRoot");
        Directory.CreateDirectory(watchDir);
        Directory.CreateDirectory(sourceDir);
        Directory.CreateDirectory(outputDir);

        var validator = new PathValidatorService(
            new TestOptionsMonitor<SecurityOptions>(new SecurityOptions { AllowedRoots = [] }),
            new TestOptionsMonitor<FileMonitorOptions>(new FileMonitorOptions { WatchPath = watchDir }),
            new TestOptionsMonitor<StorageOptions>(new StorageOptions { SourceRoot = sourceDir, OutputRoot = outputDir }));

        Assert.True(validator.Validate(Path.Combine(watchDir, "pkg1", "doc.pdf")).IsSuccess);
        Assert.True(validator.Validate(Path.Combine(sourceDir, "pkg2")).IsSuccess);
        Assert.True(validator.Validate(Path.Combine(outputDir, "out.pdf")).IsSuccess);
        Assert.False(validator.Validate(Path.Combine(_tempDir, "Outside", "evil.pdf")).IsSuccess);
    }

    [Fact]
    public void PathValidator_BlocksSymlinkOrJunctionPointingOutsideAllowedRoots_AllowsInside()
    {
        string allowedRoot = Path.Combine(_tempDir, "Allowed");
        string allowedInside = Path.Combine(allowedRoot, "RealSub");
        string outsideRoot = Path.Combine(_tempDir, "OutsideSecret");
        Directory.CreateDirectory(allowedRoot);
        Directory.CreateDirectory(allowedInside);
        Directory.CreateDirectory(outsideRoot);
        File.WriteAllText(Path.Combine(outsideRoot, "secret.pdf"), "%PDF-1.4");
        File.WriteAllText(Path.Combine(allowedInside, "ok.pdf"), "%PDF-1.4");

        string linkToOutside = Path.Combine(allowedRoot, "escape_link");
        string linkToInside = Path.Combine(allowedRoot, "safe_link");

        bool createdOutsideLink = TryCreateDirectoryLink(linkToOutside, outsideRoot);
        bool createdInsideLink = TryCreateDirectoryLink(linkToInside, allowedInside);

        Assert.True(createdOutsideLink, "Expected directory symlink or NTFS junction creation to succeed in temp dir.");
        Assert.True(createdInsideLink, "Expected directory symlink or NTFS junction creation to succeed in temp dir.");

        var validator = new PathValidatorService(
            new TestOptionsMonitor<SecurityOptions>(new SecurityOptions { AllowedRoots = [allowedRoot] }));

        var escapeRes = validator.Validate(Path.Combine(linkToOutside, "secret.pdf"));
        Assert.True(escapeRes.IsFailure);
        Assert.Contains("символической ссылки", escapeRes.Error);

        // Prefix-bypass edge case: Allowed2 vs Allowed
        string siblingDir = Path.Combine(_tempDir, "Allowed_Sibling");
        Directory.CreateDirectory(siblingDir);
        string linkToSibling = Path.Combine(allowedRoot, "sibling_link");
        if (TryCreateDirectoryLink(linkToSibling, siblingDir))
        {
            Assert.True(validator.Validate(Path.Combine(linkToSibling, "file.pdf")).IsFailure);
        }

        var safeRes = validator.Validate(Path.Combine(linkToInside, "ok.pdf"));
        Assert.True(safeRes.IsSuccess, safeRes.Error);
    }

    [Fact]
    public void PathValidator_AllowsRootInsideSymlinkParent_AndBlocksSubSymlinkOutsidePhysicalRoot()
    {
        string realParent = Path.Combine(_tempDir, "RealParent");
        string realRoot = Path.Combine(realParent, "DataRoot");
        string realSub = Path.Combine(realRoot, "target_sub");
        string outside = Path.Combine(_tempDir, "OutsideDir");
        Directory.CreateDirectory(realSub);
        Directory.CreateDirectory(outside);

        string linkParent = Path.Combine(_tempDir, "LinkParent");
        Assert.True(TryCreateDirectoryLink(linkParent, realParent));

        string configuredRoot = Path.Combine(linkParent, "DataRoot");
        string internalLink = Path.Combine(configuredRoot, "inner_link");
        string escapeLink = Path.Combine(configuredRoot, "escape_link");
        Assert.True(TryCreateDirectoryLink(internalLink, realSub));
        Assert.True(TryCreateDirectoryLink(escapeLink, outside));

        var validator = new PathValidatorService(
            new TestOptionsMonitor<SecurityOptions>(new SecurityOptions { AllowedRoots = [configuredRoot] }));

        // Normal path under symlinked parent root succeeds
        Assert.True(validator.Validate(Path.Combine(configuredRoot, "sub", "doc.pdf")).IsSuccess);
        // Internal symlink targeting canonical physical path of the root succeeds
        Assert.True(validator.Validate(Path.Combine(internalLink, "doc.pdf")).IsSuccess);
        // Symlink inside root escaping outside physical root is blocked
        var escapeRes = validator.Validate(Path.Combine(escapeLink, "secret.pdf"));
        Assert.True(escapeRes.IsFailure);
    }

    [Fact]
    public async Task WorkerWatchdogService_RedactsErrorPaths_ForNonAdmins_AndPackagesPageMasksError()
    {
        var hubContext = new CapturingHubContext();
        var services = new ServiceCollection().BuildServiceProvider();
        var watchdog = new WorkerWatchdogService(
            new ConfigurationBuilder().Build(),
            new TestOptionsMonitor<WorkerOptions>(new WorkerOptions { HeartbeatPath = Path.Combine(_tempDir, "hb") }),
            hubContext,
            services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<WorkerWatchdogService>.Instance);

        await watchdog.BroadcastPackageStatusAsync(
            Guid.NewGuid(),
            "Pkg-1",
            PackageStatus.Error,
            @"Путь недоступен: \\fileserver\secret\Pkg-1",
            CancellationToken.None);

        await watchdog.BroadcastVersionStatusAsync(
            42,
            Guid.NewGuid(),
            VersionStatus.Error,
            @"Не найден: \\fileserver\secret\Pkg-1\v1.pdf",
            1,
            "v1.pdf",
            CancellationToken.None);

        var relaxedJson = new JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        string adminJson = JsonSerializer.Serialize(hubContext.GetGroupEvents(NotificationHub.AdminsGroup), relaxedJson);
        string nonAdminJson = JsonSerializer.Serialize(hubContext.GetGroupEvents(NotificationHub.NonAdminsGroup), relaxedJson);

        Assert.Contains("fileserver", adminJson);
        Assert.DoesNotContain("fileserver", nonAdminJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", nonAdminJson, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Ошибка обработки комплекта", nonAdminJson);
        Assert.Contains("Ошибка обработки версии", nonAdminJson);

        string packagesCshtml = File.ReadAllText(Path.Combine(FindWebProjectDir(), "Pages", "Packages", "Index.cshtml"));
        Assert.Contains("Model.IsAdmin ? pkg.ErrorMessage", packagesCshtml);
        Assert.Contains("Model.IsAdmin ? ver.ErrorMessage", packagesCshtml);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 5. A-5: Hot reload via IOptionsMonitor<T> across services
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void OptionsMonitor_HotReloadsPathValidator_OutputStorage_ChangeTracking_AndWorkerServices()
    {
        string rootA = Path.Combine(_tempDir, "RootA");
        string rootB = Path.Combine(_tempDir, "RootB");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);

        // 1. PathValidatorService reacts immediately to CurrentValue changes
        var secMon = new TestOptionsMonitor<SecurityOptions>(new SecurityOptions { AllowedRoots = [rootA] });
        var validator = new PathValidatorService(secMon);
        Assert.True(validator.Validate(Path.Combine(rootA, "a.pdf")).IsSuccess);
        Assert.False(validator.Validate(Path.Combine(rootB, "b.pdf")).IsSuccess);

        secMon.Update(new SecurityOptions { AllowedRoots = [rootB] });
        Assert.False(validator.Validate(Path.Combine(rootA, "a.pdf")).IsSuccess);
        Assert.True(validator.Validate(Path.Combine(rootB, "b.pdf")).IsSuccess);

        // 2. OutputStorageService reacts immediately to StorageOptions / FileMonitorOptions changes
        var storageMon = new TestOptionsMonitor<StorageOptions>(new StorageOptions { SourceRoot = rootA, OutputRoot = string.Empty });
        var monitorMon = new TestOptionsMonitor<FileMonitorOptions>(new FileMonitorOptions { WatchPath = rootA, BufferSize = 5 });
        using var outputStorage = new OutputStorageService(storageMon, monitorMon, NullLogger<OutputStorageService>.Instance);

        Assert.False(outputStorage.IsConfigured);
        string localOut = outputStorage.ResolveOutputVersionFolder(Path.Combine(rootA, "Pkg1"), "Pkg1", "v01");
        Assert.Contains("_output", localOut);

        storageMon.Update(new StorageOptions { SourceRoot = rootA, OutputRoot = rootB });
        Assert.True(outputStorage.IsConfigured);
        string remoteOut = outputStorage.ResolveOutputVersionFolder(Path.Combine(rootA, "Pkg1"), "Pkg1", "v01");
        Assert.StartsWith(rootB, remoteOut);

        // 3. ChangeTrackingService shrinks buffer on dynamic BufferSize update
        var tracker = new ChangeTrackingService(monitorMon);
        for (int i = 0; i < 5; i++)
            tracker.OnFileChanged("Created", Path.Combine(rootA, $"f{i}.pdf"), null);
        Assert.Equal(5, tracker.GetRecentChanges().Count);

        monitorMon.Update(new FileMonitorOptions { WatchPath = rootA, BufferSize = 2 });
        tracker.OnFileChanged("Created", Path.Combine(rootA, "f_new.pdf"), null);
        Assert.Equal(2, tracker.GetRecentChanges().Count);
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // 6. H-1: Strict CSP compliance (no inline <script> or on*= handlers, safe app.js)
    // ═══════════════════════════════════════════════════════════════════════════

    [Fact]
    public void WebUi_HasNoInlineScriptsOrHandlers_OutsideAccountAuthPages_AndSafeEscapeHtml()
    {
        string webRoot = FindWebProjectDir();
        string pagesRoot = Path.Combine(webRoot, "Pages");
        string appJs = File.ReadAllText(Path.Combine(webRoot, "wwwroot", "js", "app.js"));

        // Verify escapeHtml handles all 6 dangerous characters
        Assert.Contains("&amp;", appJs);
        Assert.Contains("&lt;", appJs);
        Assert.Contains("&gt;", appJs);
        Assert.Contains("&quot;", appJs);
        Assert.Contains("&#39;", appJs);
        Assert.Contains("&#96;", appJs);

        // Verify no inline onclick= or innerHTML in app.js
        Assert.DoesNotContain("innerHTML", appJs);
        Assert.DoesNotContain("onclick=", appJs);

        var inlineScriptRegex = new Regex(@"<script(?![^>]*\bsrc\s*=)", RegexOptions.IgnoreCase);
        var inlineHandlerRegex = new Regex(@"\b(onclick|onchange|onsubmit|onload|onerror|oninput|onkeyup|onkeydown)\s*=", RegexOptions.IgnoreCase);

        foreach (string cshtmlFile in Directory.EnumerateFiles(pagesRoot, "*.cshtml", SearchOption.AllDirectories))
        {
            string fileName = Path.GetFileName(cshtmlFile);
            if (cshtmlFile.Contains(Path.Combine("Pages", "Account", "Login.cshtml"), StringComparison.OrdinalIgnoreCase) ||
                cshtmlFile.Contains(Path.Combine("Pages", "Account", "ChangePassword.cshtml"), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string content = File.ReadAllText(cshtmlFile);
            Assert.False(inlineScriptRegex.IsMatch(content), $"Inline <script> found in {fileName}");
            Assert.False(inlineHandlerRegex.IsMatch(content), $"Inline event handler found in {fileName}");
        }
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // Helpers
    // ═══════════════════════════════════════════════════════════════════════════

    private static bool TryCreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch when (OperatingSystem.IsWindows())
        {
            // Fallback to NTFS junction (works without SeCreateSymbolicLinkPrivilege / admin rights)
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            proc?.WaitForExit(5000);
            return proc?.ExitCode == 0 && Directory.Exists(linkPath);
        }
    }

    private static void SetPageUser(PageModel pageModel, string username, string role)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, username),
            new(ClaimTypes.Role, role)
        };
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestCookie"));
        pageModel.PageContext = new PageContext
        {
            HttpContext = new DefaultHttpContext { User = principal }
        };
    }

    private static HubCallerContext CreateHubContext(string connectionId, string username, string role, IPAddress remoteIp)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Connection.RemoteIpAddress = remoteIp;
        var claims = new[]
        {
            new Claim(ClaimTypes.Name, username),
            new Claim(ClaimTypes.Role, role)
        };
        var user = new ClaimsPrincipal(new ClaimsIdentity(claims, "TestCookie"));
        return new StubHubCallerContext(connectionId, user, httpContext);
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 10 && !string.IsNullOrEmpty(dir); i++)
        {
            if (File.Exists(Path.Combine(dir, "DocumentControlSystem.slnx")) ||
                Directory.Exists(Path.Combine(dir, "src", "DocumentControl.Web")))
            {
                return dir;
            }
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        throw new DirectoryNotFoundException("Could not locate DocumentControlSystem root directory.");
    }

    private static string FindWebProjectDir() => Path.Combine(FindRepoRoot(), "src", "DocumentControl.Web");
    private static string FindWorkerProjectDir() => Path.Combine(FindRepoRoot(), "src", "DocumentControl.Worker");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }

    private sealed class TestOptionsSnapshot<T> : Microsoft.Extensions.Options.IOptionsSnapshot<T> where T : class
    {
        public TestOptionsSnapshot(T value) => Value = value;
        public T Value { get; }
        public T Get(string? name) => Value;
    }

    private sealed class StubWorkerStatusService : IWorkerStatusService
    {
        public bool IsWorkerAlive { get; init; }
        public DateTime? LastHeartbeatUtc => DateTime.UtcNow;
        public int StuckQueueCount { get; init; }
    }

    private sealed class StubFileMonitorService : IFileSystemMonitorService
    {
        public bool IsRunning { get; init; }
        public string WatchPath { get; init; } = string.Empty;
        public StorageConnectionStatus ConnectionStatus { get; init; }
        public string? LastErrorMessage { get; init; }
        public event EventHandler<StorageStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public event Action<FileChangeEvent>? FileDetected { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class StubOutputStorageService : IOutputStorageService
    {
        public string OutputRoot { get; init; } = string.Empty;
        public string SourceRoot { get; init; } = string.Empty;
        public bool IsConfigured { get; init; }
        public StorageConnectionStatus ConnectionStatus { get; init; }
        public string? LastErrorMessage { get; init; }
        public event EventHandler<StorageStatusChangedEventArgs>? StatusChanged { add { } remove { } }
        public void TriggerConnectivityProbe() { }
        public string ResolveOutputVersionFolder(string packageFolderPath, string packageName, string versionOutputFolderName) => string.Empty;
        public void Dispose() { }
    }

    private sealed class StubNodeHealthMonitorService : INodeHealthMonitorService
    {
        private readonly NodesHealthSummary _summary;
        public StubNodeHealthMonitorService(NodesHealthSummary summary) => _summary = summary;
        public NodesHealthSummary GetCurrentSummary() => _summary;
    }

    private sealed record CapturedSignalREvent(string Method, object?[] Args);

    private sealed class CapturingClientProxy : IClientProxy
    {
        public List<CapturedSignalREvent> SentEvents { get; } = new();
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            SentEvents.Add(new CapturedSignalREvent(method, args));
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingHubContext : IHubContext<NotificationHub>
    {
        private readonly CapturingGroupHubClients _clients = new();
        public IHubClients Clients => _clients;
        public IGroupManager Groups { get; } = new CapturingGroupManager();
        public List<CapturedSignalREvent> GetGroupEvents(string groupName) => _clients.GetGroupProxy(groupName).SentEvents;
    }

    private sealed class CapturingGroupHubClients : IHubClients
    {
        private readonly Dictionary<string, CapturingClientProxy> _groups = new(StringComparer.Ordinal);
        private readonly CapturingClientProxy _other = new();
        public CapturingClientProxy GetGroupProxy(string groupName)
        {
            if (!_groups.TryGetValue(groupName, out var proxy))
            {
                proxy = new CapturingClientProxy();
                _groups[groupName] = proxy;
            }
            return proxy;
        }
        public IClientProxy All => _other;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _other;
        public IClientProxy Client(string connectionId) => _other;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _other;
        public IClientProxy Group(string groupName) => GetGroupProxy(groupName);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => _other;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _other;
        public IClientProxy User(string userId) => _other;
        public IClientProxy Users(IReadOnlyList<string> userIds) => _other;
    }

    private sealed class CapturingHubClients : IHubCallerClients
    {
        public CapturingClientProxy CallerProxy { get; } = new();
        private readonly CapturingClientProxy _other = new();
        public IClientProxy Caller => CallerProxy;
        public IClientProxy Others => _other;
        public IClientProxy All => _other;
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _other;
        public IClientProxy Client(string connectionId) => _other;
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _other;
        public IClientProxy Group(string groupName) => _other;
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => _other;
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _other;
        public IClientProxy OthersInGroup(string groupName) => _other;
        public IClientProxy User(string userId) => _other;
        public IClientProxy Users(IReadOnlyList<string> userIds) => _other;
    }

    private sealed class CapturingGroupManager : IGroupManager
    {
        public List<string> AddedGroups { get; } = new();
        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            AddedGroups.Add(groupName);
            return Task.CompletedTask;
        }
        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubHubCallerContext : HubCallerContext
    {
        private readonly string _connectionId;
        private readonly ClaimsPrincipal _user;
        private readonly HttpContext _httpContext;
        private readonly Microsoft.AspNetCore.Http.Features.IFeatureCollection _features;

        public StubHubCallerContext(string connectionId, ClaimsPrincipal user, HttpContext httpContext)
        {
            _connectionId = connectionId;
            _user = user;
            _httpContext = httpContext;
            var features = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
            features.Set<Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature>(new StubHttpContextFeature(httpContext));
            _features = features;
        }

        public override string ConnectionId => _connectionId;
        public override string? UserIdentifier => _user.Identity?.Name;
        public override ClaimsPrincipal? User => _user;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features => _features;
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }

        private sealed class StubHttpContextFeature : Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature
        {
            public StubHttpContextFeature(HttpContext? httpContext) => HttpContext = httpContext;
            public HttpContext? HttpContext { get; set; }
        }
    }
}
