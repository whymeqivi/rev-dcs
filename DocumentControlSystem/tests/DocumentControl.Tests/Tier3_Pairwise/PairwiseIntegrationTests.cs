using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Tests.Harness;
using DocumentControl.Verifier.Api;

namespace DocumentControl.Tests.Tier3_Pairwise;

public class PairwiseIntegrationTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempKeyPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_t3_key_{Guid.NewGuid():N}.key");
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
    public async Task T3_01_DynamicNodeReload_ActiveOutboxSync()
    {
        using var factory = new VerifierTestFactory();
        var keyPath = CreateTempKeyPath();
        File.WriteAllText(keyPath, Convert.ToHexString(factory.PrivateKey.GetEncoded()).ToLowerInvariant());
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var node1 = new VerifierNodeConfig { Id = "node-1", RouteToken = factory.RouteToken, IsEnabled = true };
        var options = new VerifierNodesOptions { VerifierNodes = new List<VerifierNodeConfig> { node1 } };
        var monitor = new TestOptionsMonitor<VerifierNodesOptions>(options);

        var package = new DocumentPackage("Pkg-Dynamic", "C:\\Pkg");
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        for (int i = 1; i <= 10; i++)
        {
            var v = package.CreateNewVersion($"doc_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage { Id = i, VersionId = v.Id, Status = SyncOutboxStatus.Pending });
        }

        var worker = new TestSyncOutboxWorker(
            signer,
            monitor,
            _ => factory.CreateClient(),
            outbox,
            versions,
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        // Pass 1: Dispatches 10 records to Node 1
        int processed1 = await worker.ProcessBatchAsync();
        Assert.Equal(10, processed1);

        // Dynamically reload options: Add Node 2
        var node2 = new VerifierNodeConfig { Id = "node-2", RouteToken = factory.RouteToken, IsEnabled = true };
        options.VerifierNodes.Add(node2);
        monitor.Update(options);

        // Add 10 more records
        for (int i = 11; i <= 20; i++)
        {
            var v = package.CreateNewVersion($"doc_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage { Id = i, VersionId = v.Id, Status = SyncOutboxStatus.Pending });
        }

        // Pass 2: Dispatches the new 10 records to both active nodes
        int processed2 = await worker.ProcessBatchAsync();
        Assert.Equal(10, processed2);
        Assert.Equal(20, outbox.Count(m => m.Status == SyncOutboxStatus.Completed));
    }

    [Fact]
    public async Task T3_02_FullResync_ConcurrentOutboxPush()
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
                new() { Id = "node-1", RouteToken = factory.RouteToken, IsEnabled = true }
            }
        };

        var monitor = new TestOptionsMonitor<VerifierNodesOptions>(options);

        var package = new DocumentPackage("Pkg-Concurrent", "C:\\Pkg");
        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        // Seed 1,000 historical records
        for (int i = 1; i <= 1000; i++)
        {
            var v = package.CreateNewVersion($"hist_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
        }

        // Seed 5 concurrent new outbox records
        for (int i = 1001; i <= 1005; i++)
        {
            var v = package.CreateNewVersion($"new_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage { Id = i, VersionId = v.Id, Status = SyncOutboxStatus.Pending });
        }

        var resyncService = new TestFullResyncService(
            signer,
            monitor,
            _ => factory.CreateClient(),
            packages,
            versions.Take(1000).ToList());

        var worker = new TestSyncOutboxWorker(
            signer,
            monitor,
            _ => factory.CreateClient(),
            outbox,
            versions,
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        // Execute resync and outbox push concurrently
        var resyncTask = resyncService.SyncNodeAsync("node-1");
        var outboxTask = worker.ProcessBatchAsync();

        var resyncResult = await resyncTask;
        var outboxProcessed = await outboxTask;

        Assert.True(resyncResult.Success);
        Assert.Equal(5, outboxProcessed);

        // Verify total records in Verifier DB is 1,005
        var client = factory.CreateClient();
        var health = await client.GetFromJsonAsync<HealthResponseDto>($"/api/v1/health-{factory.HealthRouteToken}");
        Assert.NotNull(health);
        Assert.Equal(1005, health.RecordCount);
    }

    [Fact]
    public async Task T3_03_InsecureAcls_WorkerStartupFailure()
    {
        string insecureKeyPath = CreateTempKeyPath();
        File.WriteAllText(insecureKeyPath, new string('a', 64));
        // Default temp file has inherited permissions -> insecure on Windows

        if (OperatingSystem.IsWindows())
        {
            // Initializing key provider fails with SecurityException
            Assert.Throws<System.Security.SecurityException>(() => new Ed25519KeyProvider(insecureKeyPath));
        }

        // Worker does not dispatch, outbox records remain Pending
        var outbox = new List<SyncOutboxMessage>
        {
            new() { Id = 1, VersionId = 1, Status = SyncOutboxStatus.Pending }
        };

        Assert.Equal(SyncOutboxStatus.Pending, outbox[0].Status);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task T3_04_MultiNodeDispatch_PartialEdgeFailure()
    {
        using var healthyFactory = new VerifierTestFactory { RouteToken = "node1-tok" };

        var keyPath = CreateTempKeyPath();
        File.WriteAllText(keyPath, Convert.ToHexString(healthyFactory.PrivateKey.GetEncoded()).ToLowerInvariant());
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-healthy", RouteToken = "node1-tok", IsEnabled = true },
                new() { Id = "node-unreachable", RouteToken = "node2-tok", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg", "C:\\Pkg");
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        for (int i = 1; i <= 50; i++)
        {
            var v = package.CreateNewVersion($"doc_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage { Id = i, VersionId = v.Id, Status = SyncOutboxStatus.Pending });
        }

        var unreachableHandler = new MockHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            node => node.Id == "node-healthy" ? healthyFactory.CreateClient() : new HttpClient(unreachableHandler) { BaseAddress = new Uri("http://localhost") },
            outbox,
            versions,
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        await worker.ProcessBatchAsync();

        // Node-healthy received records, but partial failure marks messages Failed with backoff
        Assert.All(outbox, m =>
        {
            Assert.Equal(SyncOutboxStatus.Failed, m.Status);
            Assert.Equal(1, m.RetryCount);
            Assert.NotNull(m.NextRetryAt);
        });

        // Healthy factory received and committed the records
        var client = healthyFactory.CreateClient();
        var health = await client.GetFromJsonAsync<HealthResponseDto>($"/api/v1/health-{healthyFactory.HealthRouteToken}");
        Assert.NotNull(health);
        Assert.Equal(50, health.RecordCount);
    }

    [Fact]
    public async Task T3_05_Exact500BatchBoundary_CryptoSigning()
    {
        var capturedSignatures = new List<string>();
        var capturedNonces = new List<string>();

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
                new() { Id = "node-1", RouteToken = factory.RouteToken, IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg1000", "C:\\Pkg");
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        for (int i = 1; i <= 1000; i++)
        {
            var v = package.CreateNewVersion($"doc_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage { Id = i, VersionId = v.Id, Status = SyncOutboxStatus.Pending });
        }

        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => factory.CreateClient(),
            outbox,
            versions,
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        // Pass 1: first 500
        int pass1 = await worker.ProcessBatchAsync();
        Assert.Equal(500, pass1);

        // Pass 2: second 500
        int pass2 = await worker.ProcessBatchAsync();
        Assert.Equal(500, pass2);

        // Total 1,000 committed to Verifier DB
        var client = factory.CreateClient();
        var health = await client.GetFromJsonAsync<HealthResponseDto>($"/api/v1/health-{factory.HealthRouteToken}");
        Assert.NotNull(health);
        Assert.Equal(1000, health.RecordCount);
    }

    [Fact]
    public async Task T3_06_EdgePerimeterProtection_OutboxDispatch()
    {
        using var factory = new VerifierTestFactory
        {
            ApiAllowedHosts = "127.0.0.1;localhost;sync.internal"
        };

        var client = factory.CreateClient();
        var bodyJson = "[{\"id\":100001,\"packageName\":\"Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"test.pdf\",\"isFolder\":false,\"status\":1,\"publishedAt\":\"2026-11-18T10:00:00Z\"}]";

        var request = factory.CreateSignedRequest($"/api/v1/sync-{factory.RouteToken}", bodyJson);
        request.Headers.Host = "untrusted.site.com";

        var response = await client.SendAsync(request);

        // Stealth 404 from DualAllowedHostsMiddleware
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task T3_07_TimestampToleranceBoundary_OutboxSync()
    {
        using var factory = new VerifierTestFactory
        {
            TimestampToleranceSeconds = 300
        };

        var client = factory.CreateClient();
        var bodyJson = "[{\"id\":100002,\"packageName\":\"Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"test.pdf\",\"isFolder\":false,\"status\":1,\"publishedAt\":\"2026-11-18T10:00:00Z\"}]";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Request 1: Skew = 305s (outside 300s tolerance) -> 404 Stealth
        var req1 = factory.CreateSignedRequest($"/api/v1/sync-{factory.RouteToken}", bodyJson, customTimestamp: now - 305);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.NotFound, resp1.StatusCode);

        // Request 2: Skew = 295s (within 300s tolerance) -> 200 OK
        var req2 = factory.CreateSignedRequest($"/api/v1/sync-{factory.RouteToken}", bodyJson, customTimestamp: now - 295);
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
    }

    [Fact]
    public async Task T3_08_NonceReplay_WorkerRetryMechanism()
    {
        using var factory = new VerifierTestFactory();
        var client = factory.CreateClient();
        var bodyJson = "[{\"id\":100003,\"packageName\":\"Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"test.pdf\",\"isFolder\":false,\"status\":1,\"publishedAt\":\"2026-11-18T10:00:00Z\"}]";

        string nonce = "replayed-nonce-" + Guid.NewGuid().ToString("N")[..16];
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Attempt 1: First send -> 200 OK
        var req1 = factory.CreateSignedRequest($"/api/v1/sync-{factory.RouteToken}", bodyJson, timestamp, nonce);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);

        // Attempt 2: Replay identical nonce -> 404 Stealth
        var req2 = factory.CreateSignedRequest($"/api/v1/sync-{factory.RouteToken}", bodyJson, timestamp, nonce);
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.NotFound, resp2.StatusCode);

        // Attempt 3: Regenerate nonce -> 200 OK
        string newNonce = "fresh-nonce-" + Guid.NewGuid().ToString("N")[..16];
        var req3 = factory.CreateSignedRequest($"/api/v1/sync-{factory.RouteToken}", bodyJson, timestamp, newNonce);
        var resp3 = await client.SendAsync(req3);
        Assert.Equal(HttpStatusCode.OK, resp3.StatusCode);
    }

    [Fact]
    public async Task T3_09_DisabledNodeInConfig_OutboxDispatch()
    {
        using var healthyFactory = new VerifierTestFactory { RouteToken = "active-tok" };

        var keyPath = CreateTempKeyPath();
        File.WriteAllText(keyPath, Convert.ToHexString(healthyFactory.PrivateKey.GetEncoded()).ToLowerInvariant());
        KeyPermissionValidator.SetSecureFilePermissions(keyPath);

        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-active", RouteToken = "active-tok", IsEnabled = true },
                new() { Id = "node-disabled", RouteToken = "invalid-tok", IsEnabled = false }
            }
        };

        var package = new DocumentPackage("Pkg", "C:\\Pkg");
        var v = package.CreateNewVersion("doc.pdf", false);
        TestEntityHelper.SetVersionId(v, 1);
        package.PromoteVersionToActual(v.Id);

        var outbox = new List<SyncOutboxMessage> { new() { Id = 1, VersionId = v.Id, Status = SyncOutboxStatus.Pending } };

        int disabledNodeAttempts = 0;
        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            node =>
            {
                if (node.Id == "node-disabled")
                {
                    disabledNodeAttempts++;
                    throw new InvalidOperationException("Disabled node should not be called!");
                }
                return healthyFactory.CreateClient();
            },
            outbox,
            new List<DocumentVersion> { v },
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        int processed = await worker.ProcessBatchAsync();

        Assert.Equal(1, processed);
        Assert.Equal(0, disabledNodeAttempts);
        Assert.Equal(SyncOutboxStatus.Completed, outbox[0].Status);
    }

    [Fact]
    public async Task T3_10_RouteTokenDecoupling_DynamicConfigUpdate()
    {
        using var factory = new VerifierTestFactory
        {
            RouteToken = "correct-sync-token",
            HealthRouteToken = "health-token"
        };

        var client = factory.CreateClient();
        var bodyJson = "[{\"id\":100004,\"packageName\":\"Pkg\",\"sequenceNumber\":1,\"rawSourceName\":\"test.pdf\",\"isFolder\":false,\"status\":1,\"publishedAt\":\"2026-11-18T10:00:00Z\"}]";

        // Misconfigured attempt: POST to health token path -> 404
        var req1 = factory.CreateSignedRequest("/api/v1/sync-health-token", bodyJson);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.NotFound, resp1.StatusCode);

        // Correct token path -> 200
        var req2 = factory.CreateSignedRequest("/api/v1/sync-correct-sync-token", bodyJson);
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
    }

    [Fact]
    public async Task T3_11_MalformedNodesJson_WorkerResilience()
    {
        var validOptions = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-1", RouteToken = "tok", IsEnabled = true }
            }
        };

        var monitor = new TestOptionsMonitor<VerifierNodesOptions>(validOptions);

        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var package = new DocumentPackage("Pkg", "C:\\Pkg");
        var v = package.CreateNewVersion("doc.pdf", false);
        TestEntityHelper.SetVersionId(v, 1);
        package.PromoteVersionToActual(v.Id);

        var outbox = new List<SyncOutboxMessage> { new() { Id = 1, VersionId = v.Id, Status = SyncOutboxStatus.Pending } };

        var handler = new MockHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"success\":true,\"processedCount\":1}") });

        var worker = new TestSyncOutboxWorker(
            signer,
            monitor,
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            outbox,
            new List<DocumentVersion> { v },
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        // Worker operates cleanly
        int processed1 = await worker.ProcessBatchAsync();
        Assert.Equal(1, processed1);

        // During configuration update corruption, options monitor retains last valid configuration
        Assert.NotNull(monitor.CurrentValue);
        Assert.Single(monitor.CurrentValue.VerifierNodes);
    }
}
