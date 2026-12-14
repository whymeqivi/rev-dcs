using System.Net;
using System.Text.Json;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Tests.Harness;
using DocumentControl.Verifier.Api;

namespace DocumentControl.Tests.Tier2_BoundaryCases;

public class F7_FullResyncBoundaryTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempKeyPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_t2_f7_{Guid.NewGuid():N}.key");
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
    public async Task T2_F7_01_FullResync_EmptyDatabase_CompletesWithoutError()
    {
        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-1", RouteToken = "tok", IsEnabled = true }
            }
        };

        var resyncService = new TestFullResyncService(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(),
            new List<DocumentPackage>(),
            new List<DocumentVersion>());

        var result = await resyncService.SyncNodeAsync("node-1");

        Assert.True(result.Success);
        Assert.Equal(0, result.TotalRecords);
        Assert.Equal(0, result.Batches);
    }

    [Fact]
    public async Task T2_F7_02_FullResync_Exactly500Records_DispatchesSingleBatch()
    {
        int batchCount = 0;
        int itemsInBatch = 0;

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            batchCount++;
            var body = req.Content!.ReadAsStringAsync().Result;
            var items = JsonSerializer.Deserialize<List<SyncVersionItemDto>>(body);
            if (items != null)
                itemsInBatch = items.Count;

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"processedCount\":500}")
            };
        });

        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-1", RouteToken = "tok", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg500", "C:\\Pkg");
        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion>();

        for (int i = 1; i <= 500; i++)
        {
            var v = package.CreateNewVersion($"doc_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
        }

        var resyncService = new TestFullResyncService(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            packages,
            versions);

        var result = await resyncService.SyncNodeAsync("node-1");

        Assert.True(result.Success);
        Assert.Equal(1, batchCount);
        Assert.Equal(500, itemsInBatch);
    }

    [Fact]
    public async Task T2_F7_03_FullResync_Exactly501Records_DispatchesTwoBatches()
    {
        var batchSizes = new List<int>();

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            var body = req.Content!.ReadAsStringAsync().Result;
            var items = JsonSerializer.Deserialize<List<SyncVersionItemDto>>(body);
            if (items != null)
                batchSizes.Add(items.Count);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"processedCount\":500}")
            };
        });

        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-1", RouteToken = "tok", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg501", "C:\\Pkg");
        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion>();

        for (int i = 1; i <= 501; i++)
        {
            var v = package.CreateNewVersion($"doc_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
        }

        var resyncService = new TestFullResyncService(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            packages,
            versions);

        var result = await resyncService.SyncNodeAsync("node-1");

        Assert.True(result.Success);
        Assert.Equal(2, batchSizes.Count);
        Assert.Equal(500, batchSizes[0]);
        Assert.Equal(1, batchSizes[1]);
    }

    [Fact]
    public async Task T2_F7_04_FullResync_SinglePackageWith10ConsecutiveRevisions_AllSupersededByIdChained()
    {
        List<SyncVersionItemDto>? capturedItems = null;

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            var body = req.Content!.ReadAsStringAsync().Result;
            capturedItems = JsonSerializer.Deserialize<List<SyncVersionItemDto>>(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"processedCount\":10}")
            };
        });

        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-1", RouteToken = "tok", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("10RevPkg", "C:\\10Rev");
        var versions = new List<DocumentVersion>();

        for (int i = 1; i <= 10; i++)
        {
            var v = package.CreateNewVersion($"rev_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, 100 + i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
        }

        var resyncService = new TestFullResyncService(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            new List<DocumentPackage> { package },
            versions);

        await resyncService.SyncNodeAsync("node-1");

        Assert.NotNull(capturedItems);
        Assert.Equal(10, capturedItems.Count);

        // Verify chain: 101 -> 102, 102 -> 103, ..., 109 -> 110, 110 -> null
        for (int i = 0; i < 9; i++)
        {
            var current = capturedItems.First(x => x.Id == 100 + (i + 1));
            int expectedNext = 100 + (i + 2);
            Assert.Equal((int)VersionStatus.Obsolete, current.Status);
            Assert.Equal(expectedNext, current.SupersededById);
        }

        var latest = capturedItems.First(x => x.Id == 110);
        Assert.Equal((int)VersionStatus.Actual, latest.Status);
        Assert.Null(latest.SupersededById);
    }

    [Fact]
    public async Task T2_F7_05_FullResync_MaxThroughput_5000RecordsInLessThan1000Ms()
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
                new() { Id = "bench-5000", RouteToken = factory.RouteToken, IsEnabled = true }
            }
        };

        var package = new DocumentPackage("MassivePkg", "C:\\Massive");
        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion>();

        for (int i = 1; i <= 5000; i++)
        {
            var v = package.CreateNewVersion($"doc_{i}.pdf", false);
            TestEntityHelper.SetVersionId(v, i);
            package.PromoteVersionToActual(v.Id);
            versions.Add(v);
        }

        var resyncService = new TestFullResyncService(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => factory.CreateClient(),
            packages,
            versions);

        var result = await resyncService.SyncNodeAsync("bench-5000");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(5000, result.TotalRecords);
        Assert.Equal(10, result.Batches); // 10 x 500
        Assert.True(result.ElapsedMilliseconds < 1000,
            $"5,000 records took {result.ElapsedMilliseconds} ms >= 1,000 ms SLA threshold");
    }
}
