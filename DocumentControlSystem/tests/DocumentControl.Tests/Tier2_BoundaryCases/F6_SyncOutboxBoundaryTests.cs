using System.Net;
using DocumentControl.Domain.Entities;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Tests.Harness;

namespace DocumentControl.Tests.Tier2_BoundaryCases;

public class F6_SyncOutboxBoundaryTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempKeyPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_t2_f6_{Guid.NewGuid():N}.key");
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
    public async Task T2_F6_01_OutboxWorker_EmptyBatch_NoPendingMessages_WorkerYields()
    {
        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "test-node", RouteToken = "tok", IsEnabled = true }
            }
        };

        var outbox = new List<SyncOutboxMessage>();
        var versions = new List<DocumentVersion>();

        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(),
            outbox,
            versions,
            new Dictionary<Guid, string>());

        int processed = await worker.ProcessBatchAsync();

        Assert.Equal(0, processed);
    }

    [Fact]
    public async Task T2_F6_02_OutboxWorker_Exactly500Messages_ProcessedInSingleBatch()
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
                new() { Id = "test-node", RouteToken = factory.RouteToken, IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg500", "C:\\Pkg500");
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        for (int i = 1; i <= 500; i++)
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

        int processed = await worker.ProcessBatchAsync();

        Assert.Equal(500, processed);
        Assert.All(outbox, m => Assert.Equal(SyncOutboxStatus.Completed, m.Status));
    }

    [Fact]
    public async Task T2_F6_03_OutboxWorker_Exactly501Messages_SplitIntoTwoBatches()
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
                new() { Id = "test-node", RouteToken = factory.RouteToken, IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg501", "C:\\Pkg501");
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        for (int i = 1; i <= 501; i++)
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

        // Batch 1
        int pass1 = await worker.ProcessBatchAsync();
        Assert.Equal(500, pass1);
        Assert.Equal(500, outbox.Count(m => m.Status == SyncOutboxStatus.Completed));
        Assert.Equal(1, outbox.Count(m => m.Status == SyncOutboxStatus.Pending));

        // Batch 2
        int pass2 = await worker.ProcessBatchAsync();
        Assert.Equal(1, pass2);
        Assert.Equal(501, outbox.Count(m => m.Status == SyncOutboxStatus.Completed));
    }

    [Fact]
    public async Task T2_F6_04_OutboxWorker_MaxRetryExceeded_CapsExponentialBackoffAt300Seconds()
    {
        var handler = new MockHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "fail-node", RouteToken = "tok", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg", "C:\\Pkg");
        var v = package.CreateNewVersion("doc.pdf", false);
        TestEntityHelper.SetVersionId(v, 1);
        package.PromoteVersionToActual(v.Id);

        var msg = new SyncOutboxMessage
        {
            Id = 1,
            VersionId = v.Id,
            Status = SyncOutboxStatus.Pending,
            RetryCount = 10 // high retry count
        };

        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            new List<SyncOutboxMessage> { msg },
            new List<DocumentVersion> { v },
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        DateTime before = DateTime.UtcNow;
        await worker.ProcessBatchAsync();

        Assert.Equal(SyncOutboxStatus.Failed, msg.Status);
        Assert.Equal(11, msg.RetryCount);
        Assert.NotNull(msg.NextRetryAt);

        // NextRetryAt should be capped at UtcNow + 300s (tolerance +/- 2s)
        double delaySeconds = (msg.NextRetryAt.Value - before).TotalSeconds;
        Assert.True(delaySeconds <= 302, $"Delay {delaySeconds} exceeded 300s cap");
        Assert.True(delaySeconds >= 298, $"Delay {delaySeconds} below 300s cap");
    }

    [Fact]
    public async Task T2_F6_05_OutboxWorker_Permanent404Response_DoesNotLoopInfinitely()
    {
        var handler = new MockHttpMessageHandler((_, _) =>
            new HttpResponseMessage(HttpStatusCode.NotFound));

        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "misconfigured-node", RouteToken = "bad-token", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg", "C:\\Pkg");
        var v = package.CreateNewVersion("doc.pdf", false);
        TestEntityHelper.SetVersionId(v, 1);
        package.PromoteVersionToActual(v.Id);

        var msg = new SyncOutboxMessage
        {
            Id = 1,
            VersionId = v.Id,
            Status = SyncOutboxStatus.Pending
        };

        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            new List<SyncOutboxMessage> { msg },
            new List<DocumentVersion> { v },
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        await worker.ProcessBatchAsync();

        // Message should be marked Failed with backoff scheduled, not spinning continuously
        Assert.Equal(SyncOutboxStatus.Failed, msg.Status);
        Assert.Equal(1, msg.RetryCount);
        Assert.NotNull(msg.NextRetryAt);
        Assert.True(msg.NextRetryAt.Value > DateTime.UtcNow);

        // Next immediate process call should NOT process it because NextRetryAt is in the future
        int processedAgain = await worker.ProcessBatchAsync();
        Assert.Equal(0, processedAgain);
    }
}
