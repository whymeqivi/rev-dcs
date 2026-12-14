using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DocumentControl.Application.Common;
using DocumentControl.Application.Configuration;
using DocumentControl.Application.Interfaces;
using DocumentControl.Application.Options;
using DocumentControl.Application.Security;
using DocumentControl.Application.Services;
using DocumentControl.Application.Sync;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure;
using DocumentControl.Infrastructure.Persistence;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Infrastructure.Sync;
using DocumentControl.Tests.Harness;
using DocumentControl.Verifier.Data;
using DocumentControl.Verifier.Models;
using DocumentControl.Verifier.Security;
using DocumentControl.Web.Hubs;
using DocumentControl.Web.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Security;

/// <summary>
/// Cross-project contract and Phase 4 security regression tests (A-8, M-7, M-10, L-9):
/// Master Ed25519SignerService + VerifierSyncClient -> real DocumentControl.Verifier WebApplicationFactory.
/// </summary>
public sealed class SyncWireContractTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _cleanupPaths = new();

    public SyncWireContractTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"dcs_wire_contract_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _cleanupPaths.Add(_tempDir);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in _cleanupPaths)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                else if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }
    }

    private (Ed25519KeyProvider KeyProvider, Ed25519SignerService Signer, string PublicKeyHex) CreateMasterSigner()
    {
        string keyPath = Path.Combine(_tempDir, $"master_{Guid.NewGuid():N}.key");
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);
        string pubHex = Convert.ToHexString(keyProvider.GetPublicKeyBytes()).ToLowerInvariant();
        return (keyProvider, signer, pubHex);
    }

    private static WebApplicationFactory<global::Program> CreateVerifierFactory(
        string dbPath,
        string publicKeyHex,
        string routeToken = "wire-sync-token-012345",
        string healthToken = "wire-health-token-01234",
        string allowedHosts = "localhost;127.0.0.1;node-a.internal;node-b.internal")
    {
        return new WebApplicationFactory<global::Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Database:Path"] = dbPath,
                    ["Hosting:Http:Ip"] = "127.0.0.1",
                    ["Hosting:Http:Port"] = "0",
                    ["Sync:RouteToken"] = routeToken,
                    ["Sync:HealthRouteToken"] = healthToken,
                    ["Sync:DcsPublicKey"] = publicKeyHex,
                    ["Sync:AllowedHosts"] = allowedHosts,
                    ["Sync:ApiAllowedHosts"] = allowedHosts,
                    ["Sync:TimestampToleranceSeconds"] = "300"
                });
            });
        });
    }

    [Fact]
    public async Task M7_A8_MasterSignerAndSyncClient_SyncV2Roundtrip_AllStatuses_AndRejectsLegacyV1()
    {
        var (_, signer, pubHex) = CreateMasterSigner();
        string verifierDb = Path.Combine(_tempDir, "verifier_v2.db");
        const string routeToken = "wire-sync-token-012345";
        const string healthToken = "wire-health-token-01234";

        using var factory = CreateVerifierFactory(verifierDb, pubHex, routeToken, healthToken);
        using var httpClient = factory.CreateClient();
        var syncClient = new VerifierSyncClient(httpClient, signer, NullLogger<VerifierSyncClient>.Instance);

        var items = new List<SyncVersionItem>
        {
            new(
                id: 810001,
                packageName: "DEMO-PKG-01",
                sequenceNumber: 1,
                rawSourceName: "DEMO-01_v1.pdf",
                isFolder: false,
                status: 2, // Obsolete
                publishedAt: DateTime.UtcNow.AddDays(-2),
                obsoletedAt: DateTime.UtcNow.AddDays(-1),
                supersededById: 810002,
                fileHashSha256: new string('a', 64),
                fileSizeBytes: 12345,
                note: "Superseded rev"),
            new(
                id: 810002,
                packageName: "DEMO-PKG-01",
                sequenceNumber: 2,
                rawSourceName: "DEMO-01_v2.pdf",
                isFolder: false,
                status: 1, // Actual
                publishedAt: DateTime.UtcNow.AddDays(-1),
                fileHashSha256: new string('b', 64),
                fileSizeBytes: 23456,
                note: "Current rev"),
            new(
                id: 810003,
                packageName: "DEMO-PKG-02",
                sequenceNumber: 1,
                rawSourceName: "DEMO-02_v1.pdf",
                isFolder: false,
                status: 4, // Canceled
                publishedAt: DateTime.UtcNow.AddDays(-1),
                obsoletedAt: DateTime.UtcNow,
                note: "Withdrawn rev")
        };

        var dispatch = await syncClient.SendBatchAsync(
            baseUrl: "http://localhost",
            routeToken: routeToken,
            items: items,
            timeoutSeconds: 10,
            forceOverwrite: false,
            ct: CancellationToken.None);

        Assert.True(dispatch.Success, dispatch.ErrorMessage);
        Assert.Equal(200, dispatch.HttpStatusCode);

        // Verify persisted records and public QR verification page
        using (var scope = factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();
            var r1 = await repo.GetByIdAsync(810001);
            var r2 = await repo.GetByIdAsync(810002);
            var r3 = await repo.GetByIdAsync(810003);

            Assert.NotNull(r1);
            Assert.Equal(PublicVersionStatus.Obsolete, r1.Status);
            Assert.Equal(810002, r1.SupersededById);

            Assert.NotNull(r2);
            Assert.Equal(PublicVersionStatus.Actual, r2.Status);

            Assert.NotNull(r3);
            Assert.Equal(PublicVersionStatus.Canceled, r3.Status);
        }

        var healthProbe = await syncClient.CheckHealthDetailedAsync("http://localhost", healthToken, 10, CancellationToken.None);
        Assert.True(healthProbe.IsOnline);
        Assert.Equal(200, healthProbe.HttpStatusCode);

        // Legacy v1 request (without X-DCS-Sig-Version: 2) MUST be rejected with Stealth 404
        string legacyBody = JsonSerializer.Serialize(new[] { new { id = 810004, packageName = "Legacy", sequenceNumber = 1, rawSourceName = "leg.pdf", status = 1, publishedAt = DateTime.UtcNow } });
        string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        string nonce = Guid.NewGuid().ToString("N");
        string v1Sig = signer.SignCanonicalPayload(ts, nonce, legacyBody);

        using var v1Req = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/sync-{routeToken}")
        {
            Content = new StringContent(legacyBody, Encoding.UTF8, "application/json")
        };
        v1Req.Headers.Add("X-DCS-Timestamp", ts);
        v1Req.Headers.Add("X-DCS-Nonce", nonce);
        v1Req.Headers.Add("X-DCS-Signature", v1Sig);

        var v1Resp = await httpClient.SendAsync(v1Req);
        Assert.Equal(HttpStatusCode.NotFound, v1Resp.StatusCode);

        // Explicit X-DCS-Sig-Version: 1 MUST also be rejected with Stealth 404
        using var v1ExplicitReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/sync-{routeToken}")
        {
            Content = new StringContent(legacyBody, Encoding.UTF8, "application/json")
        };
        v1ExplicitReq.Headers.Add("X-DCS-Sig-Version", "1");
        v1ExplicitReq.Headers.Add("X-DCS-Timestamp", ts);
        v1ExplicitReq.Headers.Add("X-DCS-Nonce", Guid.NewGuid().ToString("N"));
        v1ExplicitReq.Headers.Add("X-DCS-Signature", v1Sig);

        var v1ExplicitResp = await httpClient.SendAsync(v1ExplicitReq);
        Assert.Equal(HttpStatusCode.NotFound, v1ExplicitResp.StatusCode);
    }

    [Fact]
    public async Task M7_CrossNodeReplay_HostOrPathTampering_RejectedWithStealth404()
    {
        var (_, signer, pubHex) = CreateMasterSigner();
        string verifierDb = Path.Combine(_tempDir, "verifier_crossnode.db");
        const string routeToken = "wire-cross-token-01234";

        using var factory = CreateVerifierFactory(verifierDb, pubHex, routeToken, allowedHosts: "localhost;node-a.internal;node-b.internal");
        using var client = factory.CreateClient();

        string body = JsonSerializer.Serialize(new
        {
            versions = new[]
            {
                new { id = 810101, packageName = "CrossNode", sequenceNumber = 1, rawSourceName = "cn.pdf", status = 1, publishedAt = DateTime.UtcNow }
            },
            forceOverwrite = false
        });

        string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        string nonce = Guid.NewGuid().ToString("N");
        string path = $"/api/v1/sync-{routeToken}";

        // Signed specifically for node-a.internal
        string sigForNodeA = signer.SignCanonicalPayloadV2("POST", path, "node-a.internal", ts, nonce, body);

        // Replay to node-b.internal (even though node-b.internal is in AllowedHosts!)
        using var reqToNodeB = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        reqToNodeB.Headers.Host = "node-b.internal";
        reqToNodeB.Headers.Add("X-DCS-Sig-Version", "2");
        reqToNodeB.Headers.Add("X-DCS-Timestamp", ts);
        reqToNodeB.Headers.Add("X-DCS-Nonce", nonce);
        reqToNodeB.Headers.Add("X-DCS-Signature", sigForNodeA);

        var replayResp = await client.SendAsync(reqToNodeB);
        Assert.Equal(HttpStatusCode.NotFound, replayResp.StatusCode);

        // Sending to node-a.internal with the matching Host succeeds
        using var reqToNodeA = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        reqToNodeA.Headers.Host = "node-a.internal";
        reqToNodeA.Headers.Add("X-DCS-Sig-Version", "2");
        reqToNodeA.Headers.Add("X-DCS-Timestamp", ts);
        reqToNodeA.Headers.Add("X-DCS-Nonce", nonce);
        reqToNodeA.Headers.Add("X-DCS-Signature", sigForNodeA);

        var okResp = await client.SendAsync(reqToNodeA);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);
    }

    [Fact]
    public async Task M7_UsedNonces_PersistedInSqlite_BlocksReplayAcrossHostRestart()
    {
        var (_, signer, pubHex) = CreateMasterSigner();
        string verifierDb = Path.Combine(_tempDir, "verifier_restart_nonces.db");
        const string routeToken = "wire-restart-token-1234";

        string body = JsonSerializer.Serialize(new
        {
            versions = new[]
            {
                new { id = 810201, packageName = "RestartPkg", sequenceNumber = 1, rawSourceName = "restart.pdf", status = 1, publishedAt = DateTime.UtcNow }
            },
            forceOverwrite = false
        });

        string ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
        string nonce = "persistent-nonce-000001";
        string path = $"/api/v1/sync-{routeToken}";
        string sig = signer.SignCanonicalPayloadV2("POST", path, "localhost", ts, nonce, body);

        // Instance 1: accepts the request and commits UsedNonces + PublicVersions in one WAL transaction
        using (var factory1 = CreateVerifierFactory(verifierDb, pubHex, routeToken))
        using (var client1 = factory1.CreateClient())
        {
            using var req1 = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req1.Headers.Add("X-DCS-Sig-Version", "2");
            req1.Headers.Add("X-DCS-Timestamp", ts);
            req1.Headers.Add("X-DCS-Nonce", nonce);
            req1.Headers.Add("X-DCS-Signature", sig);

            var resp1 = await client1.SendAsync(req1);
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
        }

        // Instance 2: fresh IMemoryCache on the same SQLite DB -> replay MUST still be blocked by UsedNonces!
        using (var factory2 = CreateVerifierFactory(verifierDb, pubHex, routeToken))
        using (var client2 = factory2.CreateClient())
        {
            using var req2 = new HttpRequestMessage(HttpMethod.Post, path)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            req2.Headers.Add("X-DCS-Sig-Version", "2");
            req2.Headers.Add("X-DCS-Timestamp", ts);
            req2.Headers.Add("X-DCS-Nonce", nonce);
            req2.Headers.Add("X-DCS-Signature", sig);

            var resp2 = await client2.SendAsync(req2);
            Assert.Equal(HttpStatusCode.NotFound, resp2.StatusCode);
        }
    }

    [Fact]
    public async Task L9_M7_DeleteVersionAsync_EnqueuesCanceled_AndVerifierEnforcesCanceledMonotonicityUntilForceOverwrite()
    {
        var (_, signer, pubHex) = CreateMasterSigner();
        string masterDbPath = Path.Combine(_tempDir, "master_l9.db");
        string verifierDbPath = Path.Combine(_tempDir, "verifier_l9.db");
        const string routeToken = "wire-l9-sync-token-1234";

        var masterConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:Path"] = masterDbPath
            })
            .Build();

        var dbOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(SqliteConnectionHelper.BuildConnectionString(masterDbPath))
            .Options;

        await using var masterDb = new AppDbContext(dbOptions);
        await masterDb.Database.EnsureCreatedAsync();

        var outbox = new SyncOutboxService(masterConfig, NullLogger<SyncOutboxService>.Instance);
        await outbox.EnsureTableAsync();

        var nodesMonitor = new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions
        {
            VerifierNodes =
            [
                new VerifierNodeConfig
                {
                    Id = "node-1",
                    Name = "Node 1",
                    BaseUrl = "http://localhost",
                    RouteToken = routeToken,
                    IsEnabled = true
                }
            ]
        });

        // Create Obsolete v1 (Id=1) and Actual v2 (Id=2) in Master
        var pkg = new DocumentPackage("DEMO-L9-PKG", @"C:\Docs\DEMO-L9");
        masterDb.Packages.Add(pkg);
        await masterDb.SaveChangesAsync();

        var v1 = pkg.CreateNewVersion("v1.pdf", false);
        await masterDb.SaveChangesAsync();
        pkg.PromoteVersionToActual(v1.Id);
        await masterDb.SaveChangesAsync();

        var v2 = pkg.CreateNewVersion("v2.pdf", false);
        await masterDb.SaveChangesAsync();
        pkg.PromoteVersionToActual(v2.Id); // v1 becomes Obsolete
        await masterDb.SaveChangesAsync();

        using var verifierFactory = CreateVerifierFactory(verifierDbPath, pubHex, routeToken);
        using var httpClient = verifierFactory.CreateClient();
        var syncClient = new VerifierSyncClient(httpClient, signer, NullLogger<VerifierSyncClient>.Instance);

        // Initial push: v1=Obsolete(2), v2=Actual(1)
        var initialPush = await syncClient.SendBatchAsync(
            "http://localhost",
            routeToken,
            [
                new SyncVersionItem(v1.Id, pkg.Name, v1.SequenceNumber, v1.RawSourceName, false, 2, v1.PublishedAt, v1.ObsoletedAt, v2.Id),
                new SyncVersionItem(v2.Id, pkg.Name, v2.SequenceNumber, v2.RawSourceName, false, 1, v2.PublishedAt)
            ],
            10,
            forceOverwrite: false,
            CancellationToken.None);
        Assert.True(initialPush.Success);

        // Act 1 (L-9): Delete Obsolete v1 on Master -> must enqueue Canceled (4) in SyncOutbox atomically
        var versionService = new VersionService(
            masterDb,
            new StubPathValidator(),
            new TestOptionsMonitor<StorageOptions>(new StorageOptions()),
            new TestOptionsMonitor<WorkerOptions>(new WorkerOptions()),
            NullLogger<VersionService>.Instance,
            outbox,
            nodesMonitor);

        var delRes = await versionService.DeleteVersionAsync(v1.Id);
        Assert.True(delRes.IsSuccess);
        Assert.Null(await masterDb.Versions.FindAsync(v1.Id));

        var pending = await outbox.GetPendingAsync(["node-1"], DateTime.UtcNow, 10);
        var entry = Assert.Single(pending);
        var queuedItems = JsonSerializer.Deserialize<List<SyncVersionItem>>(entry.PayloadJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var canceledItem = Assert.Single(queuedItems);
        Assert.Equal(v1.Id, canceledItem.Id);
        Assert.Equal(4, canceledItem.Status);

        // Dispatch queued Canceled update to Verifier
        var cancelPush = await syncClient.SendBatchAsync("http://localhost", routeToken, queuedItems, 10, forceOverwrite: false, CancellationToken.None);
        Assert.True(cancelPush.Success);

        using (var scope = verifierFactory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();
            var verV1 = await repo.GetByIdAsync(v1.Id);
            Assert.NotNull(verV1);
            Assert.Equal(PublicVersionStatus.Canceled, verV1.Status);
        }

        // Act 2 (M-7 monotonicity): Try to revert Canceled v1 back to Actual (1) with forceOverwrite=false -> MUST stay Canceled!
        var revertAttempt = await syncClient.SendBatchAsync(
            "http://localhost",
            routeToken,
            [new SyncVersionItem(v1.Id, pkg.Name, v1.SequenceNumber, v1.RawSourceName, false, 1, v1.PublishedAt)],
            10,
            forceOverwrite: false,
            CancellationToken.None);
        Assert.True(revertAttempt.Success);

        using (var scope = verifierFactory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();
            var verV1 = await repo.GetByIdAsync(v1.Id);
            Assert.NotNull(verV1);
            Assert.Equal(PublicVersionStatus.Canceled, verV1.Status);
        }

        // Act 3: Admin full resync with forceOverwrite=true -> overrides terminal Canceled
        var forcePush = await syncClient.SendBatchAsync(
            "http://localhost",
            routeToken,
            [new SyncVersionItem(v1.Id, pkg.Name, v1.SequenceNumber, v1.RawSourceName, false, 1, v1.PublishedAt)],
            10,
            forceOverwrite: true,
            CancellationToken.None);
        Assert.True(forcePush.Success);

        using (var scope = verifierFactory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();
            var verV1 = await repo.GetByIdAsync(v1.Id);
            Assert.NotNull(verV1);
            Assert.Equal(PublicVersionStatus.Actual, verV1.Status);
        }
    }

    [Fact]
    public async Task M10_SsrfProtection_BlocksMetadataUnspecifiedMulticastRedirectsAndNewLoopbackInProd_AllowsRfc1918()
    {
        var (_, signer, _) = CreateMasterSigner();

        // 1. Validator rules: schemes, unspecified, link-local/metadata, multicast, RFC1918, loopback
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("file:///etc/passwd", allowLoopback: true).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("ftp://10.0.0.1:21", allowLoopback: true).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://user:pass@10.0.0.1:5100", allowLoopback: true).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://0.0.0.0:5100", allowLoopback: true).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://0.0.0.1:5100", allowLoopback: true).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://169.254.169.254/latest/meta-data", allowLoopback: true).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://[fe80::1]:5100", allowLoopback: true).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://224.0.0.1:5100", allowLoopback: true).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://127.0.0.1:5100", allowLoopback: false).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://[::1]:5100", allowLoopback: false).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://localhost:5100", allowLoopback: false).IsValid);
        Assert.False(VerifierNodeUrlValidator.ValidateBaseUrl("http://localhost.:5100", allowLoopback: false).IsValid);
        Assert.True(VerifierNodeUrlValidator.IsLoopbackBaseUrl("http://localhost.:5100"));

        // RFC1918 private networks MUST be allowed
        Assert.True(VerifierNodeUrlValidator.ValidateBaseUrl("http://10.20.30.40:5100", allowLoopback: false).IsValid);
        Assert.True(VerifierNodeUrlValidator.ValidateBaseUrl("http://172.16.5.10:5100", allowLoopback: false).IsValid);
        Assert.True(VerifierNodeUrlValidator.ValidateBaseUrl("https://192.168.10.25", allowLoopback: false).IsValid);

        // RouteToken injection checks
        Assert.False(VerifierNodeUrlValidator.IsValidRouteTokenSegment("../admin"));
        Assert.False(VerifierNodeUrlValidator.IsValidRouteTokenSegment("tok?redirect=http://evil"));
        Assert.False(VerifierNodeUrlValidator.IsValidRouteTokenSegment("tok#frag"));
        Assert.False(VerifierNodeUrlValidator.IsValidRouteTokenSegment("tok%2fsub"));
        Assert.False(VerifierNodeUrlValidator.IsValidRouteTokenSegment("tok with spaces"));
        Assert.True(VerifierNodeUrlValidator.IsValidRouteTokenSegment("sec-valid_token-123456", requireMinimumLength16: true));

        // 2. Production client with startup loopback node (allowed) vs new loopback node (blocked)
        var startupConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["environment"] = "Production",
                ["VerifierNodes:0:Id"] = "legacy-local",
                ["VerifierNodes:0:BaseUrl"] = "http://127.0.0.1:5100",
                ["VerifierNodes:0:RouteToken"] = "legacy-route-token-12345",
                ["VerifierNodes:0:IsEnabled"] = "true"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(startupConfig);
        services.AddSingleton<IEd25519Signer>(signer);
        services.AddInfrastructure(startupConfig, Path.Combine(_tempDir, "ssrf_master.db"));

        using var sp = services.BuildServiceProvider();
        var syncClient = sp.GetRequiredService<IVerifierSyncClient>();
        var items = new[] { new SyncVersionItem(1, "Pkg", 1, "a.pdf", false, 1, DateTime.UtcNow) };

        // New loopback port NOT in startup nodes.json -> blocked in Production when AllowLoopbackNodes=false
        var blockedLoopback = await syncClient.SendBatchAsync("http://127.0.0.1:5999", "valid-token-123456", items, 5, CancellationToken.None);
        Assert.False(blockedLoopback.Success);
        Assert.Contains("SSRF", blockedLoopback.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        // Cloud metadata IP -> blocked
        var blockedMetadata = await syncClient.SendBatchAsync("http://169.254.169.254", "valid-token-123456", items, 5, CancellationToken.None);
        Assert.False(blockedMetadata.Success);
        Assert.Contains("169.254", blockedMetadata.ErrorMessage!);

        // Unsafe RouteToken -> blocked
        var blockedToken = await syncClient.SendBatchAsync("http://10.0.0.5:5100", "../evil", items, 5, CancellationToken.None);
        Assert.False(blockedToken.Success);

        // 3. Redirect disabled (302 from edge node must NOT be followed)
        int requestCount = 0;
        var redirectHandler = new MockHttpMessageHandler((_, _) =>
        {
            Interlocked.Increment(ref requestCount);
            var resp = new HttpResponseMessage(HttpStatusCode.Found);
            resp.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data");
            return resp;
        });

        using var noRedirectHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
        // Test through mock handler mimicking AllowAutoRedirect=false returning 302 directly to VerifierSyncClient
        using var mockHttp = new HttpClient(redirectHandler);
        var redirectClient = new VerifierSyncClient(mockHttp, signer, NullLogger<VerifierSyncClient>.Instance);
        var redirRes = await redirectClient.SendBatchAsync("http://10.10.10.10:5100", "valid-token-123456", items, 5, CancellationToken.None);
        Assert.False(redirRes.Success);
        Assert.Equal(302, redirRes.HttpStatusCode);
        Assert.Equal(1, requestCount);

        // 4. Default Production fail-closed when env is not set in DI config + VerifierNodes:AllowLoopbackNodes=true override
        var implicitProdConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var implicitProdServices = new ServiceCollection();
        implicitProdServices.AddLogging();
        implicitProdServices.AddSingleton<IConfiguration>(implicitProdConfig);
        implicitProdServices.AddSingleton<IEd25519Signer>(signer);
        implicitProdServices.AddInfrastructure(implicitProdConfig, Path.Combine(_tempDir, "ssrf_implicit_prod.db"));
        using (var implicitSp = implicitProdServices.BuildServiceProvider())
        {
            var implicitClient = implicitSp.GetRequiredService<IVerifierSyncClient>();
            var blockedImplicit = await implicitClient.SendBatchAsync("http://127.0.0.1:5999", "valid-token-123456", items, 5, CancellationToken.None);
            Assert.False(blockedImplicit.Success);
            Assert.Contains("SSRF", blockedImplicit.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }

        var allowLoopbackConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["VerifierNodes:AllowLoopbackNodes"] = "true"
            })
            .Build();
        var allowServices = new ServiceCollection();
        allowServices.AddLogging();
        allowServices.AddSingleton<IConfiguration>(allowLoopbackConfig);
        allowServices.AddSingleton<IEd25519Signer>(signer);
        allowServices.AddInfrastructure(allowLoopbackConfig, Path.Combine(_tempDir, "ssrf_allow_loopback.db"));
        using (var allowSp = allowServices.BuildServiceProvider())
        {
            var allowMonitor = allowSp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
            Assert.True(allowMonitor.CurrentValue.AllowLoopbackNodes);
        }
    }

    [Fact]
    public async Task M7_NonStandardPortAuthority_8443_SignedByMasterAndAcceptedByVerifier_AndNginxUsesHttpHost()
    {
        var (_, signer, pubHex) = CreateMasterSigner();
        string verifierDb = Path.Combine(_tempDir, "verifier_port_8443.db");
        const string routeToken = "wire-port8443-token-1234";

        using var factory = CreateVerifierFactory(
            verifierDb,
            pubHex,
            routeToken,
            allowedHosts: "localhost;10.20.30.40:8443;10.20.30.40");

        // Wrap factory handler so Master sends to https://10.20.30.40:8443 while routing into TestServer
        using var innerClient = factory.CreateClient();
        var passthroughHandler = new MockHttpMessageHandler((req, ct) =>
        {
            var forwarded = new HttpRequestMessage(req.Method, req.RequestUri!.PathAndQuery)
            {
                Content = req.Content
            };
            foreach (var h in req.Headers)
            {
                forwarded.Headers.TryAddWithoutValidation(h.Key, h.Value);
            }
            forwarded.Headers.Host = "10.20.30.40:8443";
            return innerClient.SendAsync(forwarded, ct).GetAwaiter().GetResult();
        });

        using var masterHttp = new HttpClient(passthroughHandler);
        var syncClient = new VerifierSyncClient(masterHttp, signer, NullLogger<VerifierSyncClient>.Instance);

        var items = new[]
        {
            new SyncVersionItem(810843, "DEMO-PORT", 1, "port8443.pdf", false, 1, DateTime.UtcNow)
        };

        var res = await syncClient.SendBatchAsync("https://10.20.30.40:8443", routeToken, items, 10, CancellationToken.None);
        Assert.True(res.Success, res.ErrorMessage);
        Assert.Equal(200, res.HttpStatusCode);

        // Verify Nginx template uses $http_host (preserves non-standard port in Host header)
        string repoRoot = Path.GetFullPath(Path.Combine(FindWebProjectDir(), "..", "..", ".."));
        string nginxConf = await File.ReadAllTextAsync(Path.Combine(repoRoot, "DocumentControlVerifier", "deploy", "nginx", "dcs-verifier.conf"));
        Assert.Contains("proxy_set_header Host $http_host;", nginxConf);
        Assert.DoesNotContain("proxy_set_header Host $host;", nginxConf);
    }

    [Fact]
    public async Task Ux_AdminDiagnosticTooltip_RedactedForNonAdmins_And_ReleaseNoticePersistsOnce()
    {
        // 1. NodeHealthWatchdogService sets diagnostic hint on 404, NotificationHub redacts for NonAdmins
        var nodesOpts = new TestOptionsMonitor<VerifierNodesOptions>(new VerifierNodesOptions
        {
            VerifierNodes =
            [
                new VerifierNodeConfig
                {
                    Id = "edge-1",
                    Name = "Стройплощадка-Юг",
                    BaseUrl = "https://edge-south.internal:8443",
                    RouteToken = "sync-tok-12345678",
                    HealthRouteToken = "hlth-tok-12345678",
                    IsEnabled = true
                }
            ]
        });

        var fakeClient = new Fake404SyncClient();
        var hub = new RecordingHubContext();
        using var watchdog = new NodeHealthWatchdogService(
            nodesOpts,
            fakeClient,
            hub,
            NullLogger<NodeHealthWatchdogService>.Instance);

        // Trigger a poll cycle via reflection on private PollAllNodesAsync
        var pollMethod = typeof(NodeHealthWatchdogService).GetMethod("PollAllNodesAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        await (Task)pollMethod.Invoke(watchdog, new object[] { CancellationToken.None })!;

        var adminSummary = watchdog.GetCurrentSummary();
        var adminNode = Assert.Single(adminSummary.Nodes);
        Assert.False(adminNode.IsOnline);
        Assert.Equal(404, adminNode.HttpStatusCode);
        Assert.Equal(NodeHealthWatchdogService.SyncV2UpgradeDiagnosticHint, adminNode.DiagnosticHint);

        var redacted = NotificationHub.CreateRedactedNodeSummary(adminSummary);
        var nonAdminNode = Assert.Single(redacted.Nodes);
        Assert.Equal("Стройплощадка-Юг", nonAdminNode.NodeName);
        Assert.False(nonAdminNode.IsOnline);
        string redactedJson = JsonSerializer.Serialize(redacted);
        Assert.DoesNotContain("Sync v2", redactedJson);
        Assert.DoesNotContain("edge-south.internal", redactedJson);
        Assert.DoesNotContain("RouteToken", redactedJson);

        // 2. AdminReleaseNoticeService persistence & dismissal
        string noticePath = Path.Combine(_tempDir, "Data", "admin_release_notice.json");
        var noticeConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:AdminReleaseNoticePath"] = noticePath
            })
            .Build();

        var noticeSvc1 = new AdminReleaseNoticeService(noticeConfig, NullLogger<AdminReleaseNoticeService>.Instance);
        Assert.True(noticeSvc1.ShouldShowNotice());

        await noticeSvc1.AcknowledgeAsync("admin");
        Assert.True(File.Exists(noticePath));
        Assert.False(noticeSvc1.ShouldShowNotice());

        var state = JsonSerializer.Deserialize<AdminReleaseNoticeState>(
            await File.ReadAllTextAsync(noticePath),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        Assert.Equal(AdminReleaseNoticeService.CurrentReleaseVersion, state?.LastAcknowledgedReleaseVersion);

        // New service instance after restart reads persisted JSON -> still hidden
        var noticeSvc2 = new AdminReleaseNoticeService(noticeConfig, NullLogger<AdminReleaseNoticeService>.Instance);
        Assert.False(noticeSvc2.ShouldShowNotice());

        // 3. CSP check: _Layout.cshtml & Settings/Index.cshtml have NO inline <script> or on*= handlers
        string webRoot = FindWebProjectDir();
        string layout = await File.ReadAllTextAsync(Path.Combine(webRoot, "Pages", "Shared", "_Layout.cshtml"));
        string settings = await File.ReadAllTextAsync(Path.Combine(webRoot, "Pages", "Settings", "Index.cshtml"));
        Assert.DoesNotMatch(@"<script(?![^>]*\bsrc\s*=)[^>]*>", layout);
        Assert.DoesNotMatch(@"<script(?![^>]*\bsrc\s*=)[^>]*>", settings);
        Assert.DoesNotMatch(@"\bon[a-z]+\s*=", layout);
        Assert.DoesNotMatch(@"\bon[a-z]+\s*=", settings);
        Assert.Contains("admin-release-notice-banner", layout);
        Assert.Contains("admin-release-notice-form", layout);
    }

    [Fact]
    public async Task ReleaseNotice_ParsesCustomChangesNotification_CachesAndReloadsOnVersionChange()
    {
        string contentRoot = Path.Combine(_tempDir, "web-root");
        Directory.CreateDirectory(contentRoot);
        string changelogPath = Path.Combine(contentRoot, "CHANGES_notification.md");
        string statePath = Path.Combine(_tempDir, "Data", "custom_release_notice.json");

        await File.WriteAllTextAsync(changelogPath, """
            <!--
            Инструкция: добавьте ## <version> сверху
            -->
            # Уведомления об обновлениях

            ## 1.1.0-rc.1 (2026-12-20)

            > **Внимание:** Тестовое предупреждение об обновлении нод X-DCS-Sig-Version: 2.

            - Добавлена поддержка тестового сценария 1.
            - Исправлена ошибка парсинга 2.

            ## 1.0.0-beta (2026-12-14)

            > **Внимание:** Старое предупреждение, которое не должно попасть в верхний блок.

            - Старое изменение.
            """, Encoding.UTF8);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:AdminReleaseNoticePath"] = statePath
            })
            .Build();

        var hostEnv = new StubHostEnvironment(contentRoot);
        var svc = new AdminReleaseNoticeService(config, NullLogger<AdminReleaseNoticeService>.Instance, hostEnv);

        Assert.Equal("1.1.0-rc.1", svc.ActiveReleaseVersion);
        Assert.Equal("Внимание: Тестовое предупреждение об обновлении нод X-DCS-Sig-Version: 2.", svc.ActiveReleaseWarning);
        Assert.Equal(
            ["Добавлена поддержка тестового сценария 1.", "Исправлена ошибка парсинга 2."],
            svc.ActiveReleaseChanges);
        Assert.True(svc.ShouldShowNotice());

        await svc.AcknowledgeAsync("admin");
        Assert.False(svc.ShouldShowNotice());

        // Update file with a new top version block -> LastWriteTimeUtc changes, cache invalidates, ShouldShowNotice() flips back to true
        await File.WriteAllTextAsync(changelogPath, """
            <!-- comment -->
            ## 1.2.0 (2026-12-25)

            > **Внимание:** Критическое обновление безопасности 1.2.0.

            - Новое изменение A.
            - Новое изменение B.
            - Новое изменение C.

            ## 1.1.0-rc.1 (2026-12-20)

            - Предыдущее изменение.
            """, Encoding.UTF8);
        File.SetLastWriteTimeUtc(changelogPath, DateTime.UtcNow.AddSeconds(5));

        Assert.True(svc.ShouldShowNotice());
        Assert.Equal("1.2.0", svc.ActiveReleaseVersion);
        Assert.Equal("Внимание: Критическое обновление безопасности 1.2.0.", svc.ActiveReleaseWarning);
        Assert.Equal(
            ["Новое изменение A.", "Новое изменение B.", "Новое изменение C."],
            svc.ActiveReleaseChanges);

        // Missing file via explicit path -> safe fallback to built-in constants
        var fallbackConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Security:AdminReleaseNoticePath"] = Path.Combine(_tempDir, "Data", "fallback_notice.json"),
                ["Security:ChangesNotificationPath"] = Path.Combine(_tempDir, "nonexistent", "CHANGES_notification.md")
            })
            .Build();
        var fallbackSvc = new AdminReleaseNoticeService(fallbackConfig, NullLogger<AdminReleaseNoticeService>.Instance);
        Assert.Equal(AdminReleaseNoticeService.CurrentReleaseVersion, fallbackSvc.ActiveReleaseVersion);
        Assert.Equal(AdminReleaseNoticeService.CurrentReleaseWarning, fallbackSvc.ActiveReleaseWarning);
        Assert.Equal(AdminReleaseNoticeService.CurrentReleaseChanges, fallbackSvc.ActiveReleaseChanges);
    }

    private static string FindWebProjectDir()
    {
        string? dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && !string.IsNullOrEmpty(dir); i++)
        {
            string candidate = Path.Combine(dir, "DocumentControlSystem", "src", "DocumentControl.Web");
            if (Directory.Exists(candidate))
                return candidate;
            string direct = Path.Combine(dir, "src", "DocumentControl.Web");
            if (Directory.Exists(direct))
                return direct;
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        }
        throw new DirectoryNotFoundException("Could not locate DocumentControl.Web directory.");
    }

    private sealed class StubPathValidator : IPathValidator
    {
        public Result<string> Validate(string rawPath) => Result<string>.Success(rawPath);
    }

    private sealed class Fake404SyncClient : IVerifierSyncClient
    {
        public Task<SyncDispatchResult> SendBatchAsync(string baseUrl, string routeToken, IReadOnlyList<SyncVersionItem> items, int timeoutSeconds, CancellationToken ct)
            => Task.FromResult(new SyncDispatchResult(false, "HTTP 404 Not Found", 404));

        public Task<bool> CheckHealthAsync(string baseUrl, string healthRouteToken, int timeoutSeconds, CancellationToken ct)
            => Task.FromResult(false);

        public Task<NodeHealthProbeResult> CheckHealthDetailedAsync(string baseUrl, string healthRouteToken, int timeoutSeconds, CancellationToken ct)
            => Task.FromResult(new NodeHealthProbeResult(false, 404, "HTTP 404 Not Found"));
    }

    private sealed class RecordingHubContext : IHubContext<NotificationHub>
    {
        public IHubClients Clients { get; } = new StubHubClients();
        public IGroupManager Groups => throw new NotImplementedException();

        private sealed class StubHubClients : IHubClients
        {
            private readonly IClientProxy _proxy = new NoOpProxy();
            public IClientProxy All => _proxy;
            public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => _proxy;
            public IClientProxy Client(string connectionId) => _proxy;
            public IClientProxy Clients(IReadOnlyList<string> connectionIds) => _proxy;
            public IClientProxy Group(string groupName) => _proxy;
            public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => _proxy;
            public IClientProxy Groups(IReadOnlyList<string> groupNames) => _proxy;
            public IClientProxy User(string userId) => _proxy;
            public IClientProxy Users(IReadOnlyList<string> userIds) => _proxy;
        }

        private sealed class NoOpProxy : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
                => Task.CompletedTask;
        }
    }

    private sealed class StubHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "DocumentControl.Web";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
