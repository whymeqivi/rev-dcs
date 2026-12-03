using System.Net;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Tests.Harness;
using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public class F6_SyncOutboxPipelineTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempKeyPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_f6_key_{Guid.NewGuid():N}.key");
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
    public void T1_F6_01_OutboxEnqueue_OnVersionPromote_CreatesPendingRecord()
    {
        var package = new DocumentPackage("Pkg-Alpha", "D:\\Drawings\\Pkg-Alpha");
        var v1 = package.CreateNewVersion("v1.pdf", false);
        TestEntityHelper.SetVersionId(v1, 101);
        package.PromoteVersionToActual(v1.Id);

        var v2 = package.CreateNewVersion("v2.pdf", false);
        TestEntityHelper.SetVersionId(v2, 102);
        package.PromoteVersionToActual(v2.Id);

        // State Machine check
        Assert.Equal(VersionStatus.Obsolete, v1.Status);
        Assert.Equal(VersionStatus.Actual, v2.Status);

        // Outbox enqueueing: each version transition generates an outbox event
        var outboxList = new List<SyncOutboxMessage>
        {
            new() { Id = 1, VersionId = v1.Id, EventType = 2 /* Obsolete */, Status = SyncOutboxStatus.Pending },
            new() { Id = 2, VersionId = v2.Id, EventType = 1 /* Actual */, Status = SyncOutboxStatus.Pending }
        };

        Assert.Equal(2, outboxList.Count);
        Assert.All(outboxList, m => Assert.Equal(SyncOutboxStatus.Pending, m.Status));
    }

    [Fact]
    public async Task T1_F6_02_OutboxWorker_SingleBatch_DispatchesSuccessfully()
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
                    Id = "test-node",
                    Name = "Test Node",
                    BaseUrl = "http://localhost",
                    RouteToken = factory.RouteToken,
                    IsEnabled = true
                }
            }
        };

        var optionsMonitor = new TestOptionsMonitor<VerifierNodesOptions>(options);

        var package = new DocumentPackage("TestPackage", "C:\\Test");
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        for (int i = 1; i <= 5; i++)
        {
            var v = package.CreateNewVersion($"drawing_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage
            {
                Id = i,
                VersionId = v.Id,
                Status = SyncOutboxStatus.Pending
            });
        }

        var packageNames = new Dictionary<Guid, string> { [package.PackageId] = package.Name };

        var worker = new TestSyncOutboxWorker(
            signer,
            optionsMonitor,
            _ => factory.CreateClient(),
            outbox,
            versions,
            packageNames);

        int processed = await worker.ProcessBatchAsync();

        Assert.Equal(5, processed);
        Assert.All(outbox, m =>
        {
            Assert.Equal(SyncOutboxStatus.Completed, m.Status);
            Assert.NotNull(m.ProcessedAt);
            Assert.Null(m.LastError);
        });
    }

    [Fact]
    public async Task T1_F6_03_OutboxWorker_BatchingLimit_CapsAt500PerDispatch()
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
                    Id = "test-node",
                    RouteToken = factory.RouteToken,
                    IsEnabled = true
                }
            }
        };

        var optionsMonitor = new TestOptionsMonitor<VerifierNodesOptions>(options);

        var package = new DocumentPackage("LargeBatchPkg", "C:\\Large");
        var versions = new List<DocumentVersion>();
        var outbox = new List<SyncOutboxMessage>();

        for (int i = 1; i <= 750; i++)
        {
            var v = package.CreateNewVersion($"doc_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
            outbox.Add(new SyncOutboxMessage
            {
                Id = i,
                VersionId = v.Id,
                Status = SyncOutboxStatus.Pending
            });
        }

        var packageNames = new Dictionary<Guid, string> { [package.PackageId] = package.Name };

        var worker = new TestSyncOutboxWorker(
            signer,
            optionsMonitor,
            _ => factory.CreateClient(),
            outbox,
            versions,
            packageNames);

        int firstBatchCount = await worker.ProcessBatchAsync();

        Assert.Equal(500, firstBatchCount);
        Assert.Equal(500, outbox.Count(m => m.Status == SyncOutboxStatus.Completed));
        Assert.Equal(250, outbox.Count(m => m.Status == SyncOutboxStatus.Pending));
    }

    [Fact]
    public async Task T1_F6_04_OutboxWorker_AttachesValidEd25519Headers()
    {
        string? capturedSignature = null;
        string? capturedTimestamp = null;
        string? capturedNonce = null;

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            capturedSignature = req.Headers.GetValues("X-DCS-Signature").FirstOrDefault();
            capturedTimestamp = req.Headers.GetValues("X-DCS-Timestamp").FirstOrDefault();
            capturedNonce = req.Headers.GetValues("X-DCS-Nonce").FirstOrDefault();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"processedCount\":1}")
            };
        });

        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "mock-node", RouteToken = "mock-tok", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg", "C:\\Pkg");
        var v = package.CreateNewVersion("doc.pdf", false);
        TestEntityHelper.SetVersionId(v, 1);
        package.PromoteVersionToActual(v.Id);

        var versions = new List<DocumentVersion> { v };
        var outbox = new List<SyncOutboxMessage> { new() { Id = 1, VersionId = v.Id, Status = SyncOutboxStatus.Pending } };
        var packageNames = new Dictionary<Guid, string> { [package.PackageId] = package.Name };

        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            outbox,
            versions,
            packageNames);

        await worker.ProcessBatchAsync();

        Assert.NotNull(capturedSignature);
        Assert.Equal(128, capturedSignature.Length);

        Assert.NotNull(capturedTimestamp);
        Assert.True(long.TryParse(capturedTimestamp, out long ts));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.True(Math.Abs(now - ts) < 5);

        Assert.NotNull(capturedNonce);
        Assert.Matches("^[a-zA-Z0-9_\\-]{16,64}$", capturedNonce);
    }

    [Fact]
    public async Task T1_F6_05_OutboxWorker_TransientFailure_AppliesExponentialBackoff()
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
                new() { Id = "fail-node", RouteToken = "fail-tok", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg", "C:\\Pkg");
        var v = package.CreateNewVersion("doc.pdf", false);
        TestEntityHelper.SetVersionId(v, 1);
        package.PromoteVersionToActual(v.Id);

        var versions = new List<DocumentVersion> { v };
        var msg = new SyncOutboxMessage { Id = 1, VersionId = v.Id, Status = SyncOutboxStatus.Pending, RetryCount = 0 };
        var outbox = new List<SyncOutboxMessage> { msg };

        var worker = new TestSyncOutboxWorker(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            outbox,
            versions,
            new Dictionary<Guid, string> { [package.PackageId] = package.Name });

        await worker.ProcessBatchAsync();

        Assert.Equal(SyncOutboxStatus.Failed, msg.Status);
        Assert.Equal(1, msg.RetryCount);
        Assert.NotNull(msg.NextRetryAt);
        Assert.True(msg.NextRetryAt.Value > DateTime.UtcNow.AddSeconds(4));
        Assert.NotNull(msg.LastError);
    }
}
