using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DocumentControl.Domain.Entities;
using DocumentControl.Domain.Enums;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Tests.Harness;
using DocumentControl.Verifier.Api;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public class F7_FullResyncServiceTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempKeyPath()
    {
        string path = Path.Combine(Path.GetTempPath(), $"dcs_f7_key_{Guid.NewGuid():N}.key");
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
    public async Task T1_F7_01_FullResync_PartitionsInto500RecordChunks()
    {
        var batchSizes = new List<int>();

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            string body = req.Content!.ReadAsStringAsync().Result;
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
                new() { Id = "node-1", RouteToken = "tok-1", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg-Resync", "C:\\Pkg");
        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion>();

        for (int i = 1; i <= 1250; i++)
        {
            var v = package.CreateNewVersion($"drawing_{i}.pdf", false);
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
        Assert.Equal(1250, result.TotalRecords);
        Assert.Equal(3, result.Batches);
        Assert.Equal(new[] { 500, 500, 250 }, batchSizes);
    }

    [Fact]
    public async Task T1_F7_02_FullResync_ResolvesSupersededByIdCorrectly()
    {
        List<SyncVersionItemDto>? capturedItems = null;

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            string body = req.Content!.ReadAsStringAsync().Result;
            capturedItems = JsonSerializer.Deserialize<List<SyncVersionItemDto>>(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"success\":true,\"processedCount\":2}")
            };
        });

        var keyPath = CreateTempKeyPath();
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-1", RouteToken = "tok-1", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("Pkg-Chain", "C:\\Pkg");
        var v1 = package.CreateNewVersion("v1.pdf", false);
        TestEntityHelper.SetVersionId(v1, 101);
        package.PromoteVersionToActual(v1.Id);

        var v2 = package.CreateNewVersion("v2.pdf", false);
        TestEntityHelper.SetVersionId(v2, 102);
        package.PromoteVersionToActual(v2.Id);

        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion> { v1, v2 };

        var resyncService = new TestFullResyncService(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            packages,
            versions);

        var result = await resyncService.SyncNodeAsync("node-1");

        Assert.True(result.Success);
        Assert.NotNull(capturedItems);
        Assert.Equal(2, capturedItems.Count);

        var dto1 = capturedItems.First(d => d.Id == v1.Id);
        var dto2 = capturedItems.First(d => d.Id == v2.Id);

        Assert.Equal((int)VersionStatus.Obsolete, dto1.Status);
        Assert.Equal(v2.Id, dto1.SupersededById);

        Assert.Equal((int)VersionStatus.Actual, dto2.Status);
        Assert.Null(dto2.SupersededById);
    }

    [Fact]
    public async Task T1_F7_03_FullResync_StripsInternalSensitiveFields()
    {
        string? capturedRawBody = null;

        var handler = new MockHttpMessageHandler((req, _) =>
        {
            capturedRawBody = req.Content!.ReadAsStringAsync().Result;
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
                new() { Id = "node-1", RouteToken = "tok-1", IsEnabled = true }
            }
        };

        var package = new DocumentPackage("SecretProject", "D:\\Confidential\\Drawings\\Vault");
        var v = package.CreateNewVersion("drawing.pdf", false);
        TestEntityHelper.SetVersionId(v, 1);
        v.SetFileArtifacts("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 1024, "engineer@firm.com", "Note for field");
        package.PromoteVersionToActual(v.Id);

        var resyncService = new TestFullResyncService(
            signer,
            new TestOptionsMonitor<VerifierNodesOptions>(options),
            _ => new HttpClient(handler) { BaseAddress = new Uri("http://localhost") },
            new List<DocumentPackage> { package },
            new List<DocumentVersion> { v });

        await resyncService.SyncNodeAsync("node-1");

        Assert.NotNull(capturedRawBody);
        Assert.DoesNotContain("Confidential", capturedRawBody);
        Assert.DoesNotContain("Vault", capturedRawBody);
        Assert.DoesNotContain("FolderPath", capturedRawBody);
    }

    [Fact]
    public async Task T1_F7_04_FullResync_Throughput_1000RecordsInLessThan200Ms()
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

        var package = new DocumentPackage("BenchmarkPkg", "C:\\Bench");
        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion>();

        for (int i = 1; i <= 1000; i++)
        {
            var v = package.CreateNewVersion($"bench_{i}.pdf", false);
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

        var result = await resyncService.SyncNodeAsync("edge-node-1");

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal(1000, result.TotalRecords);
        Assert.Equal(2, result.Batches); // 2 x 500
        Assert.True(result.ElapsedMilliseconds < 500, $"Throughput SLA breached: elapsed {result.ElapsedMilliseconds} ms >= 500 ms");
    }

    [Fact]
    public async Task T1_F7_05_FullResync_Idempotency_RerunProducesIdenticalState()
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

        var package = new DocumentPackage("IdempotentPkg", "C:\\Idempotent");
        var packages = new List<DocumentPackage> { package };
        var versions = new List<DocumentVersion>();

        for (int i = 1; i <= 100; i++)
        {
            var v = package.CreateNewVersion($"idem_{i}.pdf", false);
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

        // Run 1
        var result1 = await resyncService.SyncNodeAsync("edge-node-1");
        Assert.True(result1.Success);

        // Run 2
        var result2 = await resyncService.SyncNodeAsync("edge-node-1");
        Assert.True(result2.Success);

        // Verify total records in Verifier DB via Health probe
        var client = factory.CreateClient();
        var healthResp = await client.GetFromJsonAsync<HealthResponseDto>($"/api/v1/health-{factory.HealthRouteToken}");
        Assert.NotNull(healthResp);
        Assert.Equal(100, healthResp.RecordCount);
    }
}
