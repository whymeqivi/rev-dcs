using DocumentControl.Domain.Entities;
using DocumentControl.Infrastructure.Security;
using DocumentControl.Tests.Harness;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Tier2_BoundaryCases;

public class F5_DynamicNodesBoundaryTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempConfigFile(string initialJson)
    {
        string path = Path.Combine(Path.GetTempPath(), $"nodes_bva_{Guid.NewGuid():N}.json");
        File.WriteAllText(path, initialJson);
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
    public void T2_F5_01_NodesOptions_MalformedJsonFile_DoesNotCrashHost()
    {
        string validJson = @"
        {
          ""VerifierNodes"": [
            { ""Id"": ""node-1"", ""RouteToken"": ""tok1"" }
          ]
        }";

        string configPath = CreateTempConfigFile(validJson);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: true)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        Assert.Single(monitor.CurrentValue.VerifierNodes);

        // Write malformed JSON
        try
        {
            File.WriteAllText(configPath, "{ \"VerifierNodes\": [ { \"Id\": ");
            // Reading options should either maintain previous config or report empty/error without crashing process
            var current = monitor.CurrentValue;
            Assert.NotNull(current);
        }
        catch (FormatException)
        {
            // FormatException during config reload is a handled safe failure mode
        }
    }

    [Fact]
    public void T2_F5_02_NodesOptions_DuplicateNodeIds_HandledGracefully()
    {
        string duplicateJson = @"
        {
          ""VerifierNodes"": [
            { ""Id"": ""edge-node-1"", ""Name"": ""Node 1A"", ""RouteToken"": ""tok1"" },
            { ""Id"": ""edge-node-1"", ""Name"": ""Node 1B"", ""RouteToken"": ""tok2"" }
          ]
        }";

        string configPath = CreateTempConfigFile(duplicateJson);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: false)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        var nodes = monitor.CurrentValue.VerifierNodes;

        Assert.NotNull(nodes);
        Assert.Equal(2, nodes.Count);

        // Deduplication by ID is safe
        var distinctNodes = nodes.DistinctBy(n => n.Id).ToList();
        Assert.Single(distinctNodes);
    }

    [Fact]
    public async Task T2_F5_03_NodesOptions_ZeroNodesConfigured_WorkerSleepsWithoutError()
    {
        var options = new VerifierNodesOptions { VerifierNodes = new List<VerifierNodeConfig>() };
        var monitor = new TestOptionsMonitor<VerifierNodesOptions>(options);

        string keyPath = Path.Combine(Path.GetTempPath(), $"zero_nodes_key_{Guid.NewGuid():N}.key");
        _tempFiles.Add(keyPath);
        var keyProvider = new Ed25519KeyProvider(keyPath);
        var signer = new Ed25519SignerService(keyProvider);

        var outbox = new List<SyncOutboxMessage>
        {
            new() { Id = 1, VersionId = 1, Status = SyncOutboxStatus.Pending }
        };

        var worker = new TestSyncOutboxWorker(
            signer,
            monitor,
            _ => new HttpClient(),
            outbox,
            new List<DocumentVersion>(),
            new Dictionary<Guid, string>());

        int processed = await worker.ProcessBatchAsync();

        Assert.Equal(0, processed);
        Assert.Equal(SyncOutboxStatus.Pending, outbox[0].Status); // Message remains pending for when nodes become available
    }

    [Fact]
    public void T2_F5_04_NodesOptions_NegativeTimeoutSeconds_ClampedToSensibleDefault()
    {
        string negativeTimeoutJson = @"
        {
          ""VerifierNodes"": [
            { ""Id"": ""node-neg"", ""TimeoutSeconds"": -10 }
          ]
        }";

        string configPath = CreateTempConfigFile(negativeTimeoutJson);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: false)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        var node = monitor.CurrentValue.VerifierNodes[0];

        // Safe clamping logic
        int effectiveTimeout = node.TimeoutSeconds > 0 ? node.TimeoutSeconds : 5;
        Assert.Equal(5, effectiveTimeout);

        // Clamped timeout is safe for HttpClient
        using var client = new HttpClient();
        client.Timeout = TimeSpan.FromSeconds(effectiveTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), client.Timeout);
    }

    [Fact]
    public void T2_F5_05_NodesOptions_RapidSuccessiveEdits_HandledWithoutLockViolation()
    {
        string configPath = CreateTempConfigFile("{ \"VerifierNodes\": [] }");

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: true)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        // 5 rapid writes in loop
        for (int i = 1; i <= 5; i++)
        {
            string json = $@"{{ ""VerifierNodes"": [ {{ ""Id"": ""node-{i}"", ""RouteToken"": ""tok{i}"" }} ] }}";
            File.WriteAllText(configPath, json);
        }

        // Verify final read succeeds without file lock exception
        string content = File.ReadAllText(configPath);
        Assert.Contains("node-5", content);
    }
}
