using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security;
using System.Text.Json;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Tests.Harness;
using DocumentControl.Verifier.Api;
using DocumentControl.Verifier.Data;
using Microsoft.Extensions.DependencyInjection;

namespace DocumentControl.Tests.Tier4_Scenarios;

public class RealWorldScenarioTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempKeyPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_t4_key_{Guid.NewGuid():N}.key");
        _tempFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try
            {
                if (File.Exists(file))
                    File.Delete(file);
            }
            catch { }
        }
    }

    [Fact]
    public async Task Scenario1_RealisticDrawingRevisionRegistrationAndVerifierPushSync()
    {
        using var factory = new VerifierTestFactory();
        var keyPath = CreateTempKeyPath();
        File.WriteAllText(keyPath, Convert.ToHexString(factory.PrivateKey.GetEncoded()).ToLowerInvariant());
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new()
                {
                    Id = "edge-node-1",
                    BaseUrl = "http://localhost",
                    RouteToken = factory.RouteToken,
                    IsEnabled = true
                }
            }
        };

        // 1. DCS Master creates Package "71" with Revision 1 (Id=44, Status=Actual)
        var package = new DocumentPackage("71", "D:\\Drawings\\Package71");
        var rev44 = package.CreateNewVersion("388_21-2-Р-ИС-4.8.6-КЖ4_Изм.1.pdf", false);
        TestEntityHelper.SetVersionId(rev44, 44);
        rev44.SetFileArtifacts("aa65a4821ecb316231327471fbc545aafc136a5620c1bd3e72efcad2a79ebec6", 21354990, "engineer1", "Initial Release");
        package.PromoteVersionToActual(rev44.Id);

        // 2. Revision 2 (Id=45) is registered
        var rev45 = package.CreateNewVersion("С-79-РД-СВСиУ4.14 Оп6С3.pdf", false);
        TestEntityHelper.SetVersionId(rev45, 45);
        rev45.SetFileArtifacts("b7a2d89f1c4e7f3b5e9a2d89f1c4e7f3b5e9a2d89f1c4e7f3b5e9a2d89f1c4e7", 39343778, "engineer2", "Superseding Release");

        // 3. Promote Rev 45 to Actual -> Rev 44 becomes Obsolete with SupersededById = 45
        package.PromoteVersionToActual(rev45.Id);

        Assert.Equal(VersionStatus.Obsolete, rev44.Status);
        Assert.Equal(VersionStatus.Actual, rev45.Status);

        // 4. Outbox events committed atomically
        var outbox = new List<SyncOutboxMessage>
        {
            new() { Id = 1, VersionId = rev44.Id, EventType = (int)VersionStatus.Obsolete, Status = SyncOutboxStatus.Pending },
            new() { Id = 2, VersionId = rev45.Id, EventType = (int)VersionStatus.Actual, Status = SyncOutboxStatus.Pending }
        };

        var versions = new List<DocumentVersion> { rev44, rev45 };
        var packageNames = new Dictionary<Guid, string> { [package.PackageId] = package.Name };

        // 5. SyncOutboxWorker signs and dispatches batch
        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => factory.CreateClient(),
            outbox,
            versions,
            packageNames);

        int processed = await worker.ProcessBatchAsync();
        Assert.Equal(2, processed);
        Assert.All(outbox, m => Assert.Equal(SyncOutboxStatus.Completed, m.Status));

        // 6. Verifier database verification
        using var scope = factory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IVerificationRepository>();

        var ver44Entity = await repo.GetByIdAsync(44);
        Assert.NotNull(ver44Entity);
        Assert.Equal(2, (int)ver44Entity.Status); // Obsolete
        Assert.Equal(45, ver44Entity.SupersededById);

        var ver45Entity = await repo.GetByIdAsync(45);
        Assert.NotNull(ver45Entity);
        Assert.Equal(1, (int)ver45Entity.Status); // Actual
        Assert.Null(ver45Entity.SupersededById);
        Assert.Equal("b7a2d89f1c4e7f3b5e9a2d89f1c4e7f3b5e9a2d89f1c4e7f3b5e9a2d89f1c4e7", ver45Entity.FileHashSha256);

        // 7. Verify Verifier UI Endpoints /v/45 and /v/44
        var client = factory.CreateClient();

        var resp45 = await client.GetAsync("/v/45");
        Assert.Equal(HttpStatusCode.OK, resp45.StatusCode);
        string html45 = await resp45.Content.ReadAsStringAsync();
        Assert.Contains("banner--actual", html45);
        Assert.Contains("АКТУАЛЬНА", WebUtility.HtmlDecode(html45));

        var resp44 = await client.GetAsync("/v/44");
        Assert.Equal(HttpStatusCode.OK, resp44.StatusCode);
        string html44 = await resp44.Content.ReadAsStringAsync();
        Assert.Contains("banner--obsolete", html44);
        Assert.Contains("УСТАРЕЛА", WebUtility.HtmlDecode(html44));
        Assert.Contains("000045", html44); // Points to replacement version
    }

    [Fact]
    public async Task Scenario2_DynamicEdgeNodeAdditionUnderActiveLoad()
    {
        using var node1Factory = new VerifierTestFactory { RouteToken = "tok-node1" };
        using var node2Factory = new VerifierTestFactory { RouteToken = "tok-node2", CustomDcsPublicKey = node1Factory.PublicKeyHex };

        var keyPath = CreateTempKeyPath();
        File.WriteAllText(keyPath, Convert.ToHexString(node1Factory.PrivateKey.GetEncoded()).ToLowerInvariant());
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var node1Config = new VerifierNodeConfig { Id = "edge-node-1", RouteToken = "tok-node1", IsEnabled = true };
        var options = new VerifierNodesOptions { VerifierNodes = new List<VerifierNodeConfig> { node1Config } };
        var monitor = new TestOptionsMonitor<VerifierNodesOptions>(options);

        var package = new DocumentPackage("ScalePkg", "C:\\Scale");
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        // Step 1: Promote 5 versions to Node 1
        for (int i = 1; i <= 5; i++)
        {
            var v = package.CreateNewVersion($"scale_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage { Id = i, VersionId = v.Id, Status = SyncOutboxStatus.Pending });
        }

        var worker = new TestSyncOutboxWorker(
            signer,
            monitor,
            node => node.Id == "edge-node-1" ? node1Factory.CreateClient() : node2Factory.CreateClient(),
            outbox,
            versions,
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        await worker.ProcessBatchAsync();

        // Node 1 has 5 records
        var client1 = node1Factory.CreateClient();
        var health1 = await client1.GetFromJsonAsync<HealthResponseDto>($"/api/v1/health-{node1Factory.HealthRouteToken}");
        Assert.NotNull(health1);
        Assert.Equal(5, health1.RecordCount);

        // Step 2: Dynamic addition of Node 2 without worker restart
        var node2Config = new VerifierNodeConfig { Id = "edge-node-2", RouteToken = "tok-node2", IsEnabled = true };
        options.VerifierNodes.Add(node2Config);
        monitor.Update(options);

        // Step 3: Promote 5 more versions
        for (int i = 6; i <= 10; i++)
        {
            var v = package.CreateNewVersion($"scale_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage { Id = i, VersionId = v.Id, Status = SyncOutboxStatus.Pending });
        }

        await worker.ProcessBatchAsync();

        // Node 1 has all 10 records
        var health1After = await client1.GetFromJsonAsync<HealthResponseDto>($"/api/v1/health-{node1Factory.HealthRouteToken}");
        Assert.NotNull(health1After);
        Assert.Equal(10, health1After.RecordCount);

        // Node 2 has the 5 new records
        var client2 = node2Factory.CreateClient();
        var health2After = await client2.GetFromJsonAsync<HealthResponseDto>($"/api/v1/health-{node2Factory.HealthRouteToken}");
        Assert.NotNull(health2After);
        Assert.Equal(5, health2After.RecordCount);
    }

    [Fact]
    public async Task Scenario3_FullHistoricalRegistryResyncBenchmark()
    {
        using var factory = new VerifierTestFactory();
        var keyPath = CreateTempKeyPath();
        File.WriteAllText(keyPath, Convert.ToHexString(factory.PrivateKey.GetEncoded()).ToLowerInvariant());
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "edge-node-resync", RouteToken = factory.RouteToken, IsEnabled = true }
            }
        };

        var package = new DocumentPackage("HistoricalRegistry", "D:\\Drawings\\Archive");
        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion>();

        // 1,200 historical drawing versions
        for (int i = 1; i <= 1200; i++)
        {
            var v = package.CreateNewVersion($"dwg_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            v.SetFileArtifacts("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 500000);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
        }

        var resyncService = new TestFullResyncService(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => factory.CreateClient(),
            packages,
            versions);

        var sw = Stopwatch.StartNew();
        var result = await resyncService.SyncNodeAsync("edge-node-resync");
        sw.Stop();

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1200, result.TotalRecords);
        Assert.Equal(3, result.Batches); // 500 + 500 + 200

        // SLA: < 200 ms per 1,000 records -> for 1,200 records: < 250 ms
        Assert.True(result.ElapsedMilliseconds < 250,
            $"Throughput SLA violated: {result.ElapsedMilliseconds} ms for 1,200 records");

        // Verify Verifier DB
        var client = factory.CreateClient();
        var health = await client.GetFromJsonAsync<HealthResponseDto>($"/api/v1/health-{factory.HealthRouteToken}");
        Assert.NotNull(health);
        Assert.Equal(1200, health.RecordCount);
    }

    [Fact]
    public void Scenario4_FailSecureKeyPermissionStartupLockdown()
    {
        if (!OperatingSystem.IsWindows())
            return;

        // Key File A: Insecure (inheritance enabled)
        string insecureKeyPath = CreateTempKeyPath();
        File.WriteAllText(insecureKeyPath, new string('a', 64));

        var exA = Assert.Throws<SecurityException>(() => new Ed25519KeyProvider(insecureKeyPath));
        Assert.Contains("inheritance", exA.Message, StringComparison.OrdinalIgnoreCase);

        // Key File B: Locked down (inheritance blocked, exclusive SYSTEM + user)
        string secureKeyPath = CreateTempKeyPath();
        File.WriteAllText(secureKeyPath, new string('b', 64));
        KeyPermissionValidator.SetSecureFilePermissions(secureKeyPath);

        var providerB = new Ed25519KeyProvider(secureKeyPath);
        Assert.Equal(32, providerB.GetPrivateKeyBytes().Length);
        Assert.Equal(32, providerB.GetPublicKeyBytes().Length);

        // Signing succeeds with secure key
        var signer = new Ed25519SignerService(providerB);
        string sig = signer.SignCanonicalPayload("1731920000", "nonce-secure-test-12", "[]");
        Assert.Equal(128, sig.Length);
    }

    [Fact]
    public async Task Scenario5_Stealth404PerimeterBreachDefense()
    {
        using var factory = new VerifierTestFactory
        {
            RouteToken = "sync-secret-token",
            HealthRouteToken = "health-secret-token",
            ApiAllowedHosts = "127.0.0.1;localhost;sync.internal"
        };

        var client = factory.CreateClient();
        var bodyJson = "[{\"id\":999999,\"packageName\":\"AdversarialScan\",\"sequenceNumber\":1,\"rawSourceName\":\"test.pdf\",\"isFolder\":false,\"status\":1,\"publishedAt\":\"2026-11-18T10:00:00Z\"}]";

        // Attack 1: GET health endpoint with SyncRouteToken
        var resp1 = await client.GetAsync($"/api/v1/health-{factory.RouteToken}");
        Assert.Equal(HttpStatusCode.NotFound, resp1.StatusCode);

        // Attack 2: Spoofed Host header
        var req2 = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/health-{factory.HealthRouteToken}");
        req2.Headers.Host = "evil-attacker.com";
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.NotFound, resp2.StatusCode);

        // Attack 3: Disallowed remote IP
        using var factoryRemoteIp = new VerifierTestFactory
        {
            RemoteIp = IPAddress.Parse("198.51.100.22")
        };
        var clientRemote = factoryRemoteIp.CreateClient();
        var resp3 = await clientRemote.GetAsync($"/api/v1/health-{factoryRemoteIp.HealthRouteToken}");
        Assert.Equal(HttpStatusCode.NotFound, resp3.StatusCode);

        // Attack 4: POST sync endpoint with HealthRouteToken
        var req4 = factory.CreateSignedRequest($"/api/v1/sync-{factory.HealthRouteToken}", bodyJson);
        var resp4 = await client.SendAsync(req4);
        Assert.Equal(HttpStatusCode.NotFound, resp4.StatusCode);

        // Attack 5: Tampered signature on sync route
        var req5 = factory.CreateSignedRequest($"/api/v1/sync-{factory.RouteToken}", bodyJson, customSignature: new string('0', 128));
        var resp5 = await client.SendAsync(req5);
        Assert.Equal(HttpStatusCode.NotFound, resp5.StatusCode);

        // Baseline 1: Authorized health probe -> 200 OK
        var respBase1 = await client.GetAsync($"/api/v1/health-{factory.HealthRouteToken}");
        Assert.Equal(HttpStatusCode.OK, respBase1.StatusCode);

        // Baseline 2: Authorized signed sync -> 200 OK
        var reqBase2 = factory.CreateSignedRequest($"/api/v1/sync-{factory.RouteToken}", bodyJson);
        var respBase2 = await client.SendAsync(reqBase2);
        Assert.Equal(HttpStatusCode.OK, respBase2.StatusCode);
    }
}
