using System.Text.Json;
using DocumentControl.Tests.Harness;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Tier1_FeatureCoverage;

public class F5_DynamicNodeConfigurationTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private string CreateTempConfigFile(string initialJson)
    {
        string path = Path.Combine(Path.GetTempPath(), $"nodes_test_{Guid.NewGuid():N}.json");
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
                {
                    File.Delete(file);
                }
            }
            catch
            {
                // Ignore cleanup errors
            }
        }
    }

    private static async Task<bool> WaitForConditionAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
                return true;
            await Task.Delay(50);
        }
        return condition();
    }

    [Fact]
    public void T1_F5_01_NodesOptions_InitialLoad_LoadsConfiguredNodes()
    {
        string json = @"
        {
          ""VerifierNodes"": [
            {
              ""Id"": ""edge-node-1"",
              ""Name"": ""Edge Node 1 (Local)"",
              ""BaseUrl"": ""http://127.0.0.1:5100"",
              ""RouteToken"": ""sec-e4b7891f"",
              ""HealthRouteToken"": ""hlt-a1c2345e"",
              ""IsEnabled"": true,
              ""TimeoutSeconds"": 10
            },
            {
              ""Id"": ""edge-node-2"",
              ""Name"": ""Edge Node 2 (Remote)"",
              ""BaseUrl"": ""http://127.0.0.1:5200"",
              ""RouteToken"": ""sec-f5c8902a"",
              ""HealthRouteToken"": ""hlt-b2d3456f"",
              ""IsEnabled"": true,
              ""TimeoutSeconds"": 15
            }
          ]
        }";

        string configPath = CreateTempConfigFile(json);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: true)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        var options = monitor.CurrentValue;

        Assert.NotNull(options.VerifierNodes);
        Assert.Equal(2, options.VerifierNodes.Count);
        Assert.Equal("edge-node-1", options.VerifierNodes[0].Id);
        Assert.Equal("http://127.0.0.1:5100", options.VerifierNodes[0].BaseUrl);
        Assert.Equal("edge-node-2", options.VerifierNodes[1].Id);
        Assert.Equal(15, options.VerifierNodes[1].TimeoutSeconds);
    }

    [Fact]
    public async Task T1_F5_02_NodesOptions_AddNodeAtRuntime_DetectsWithoutRestart()
    {
        string initialJson = @"
        {
          ""VerifierNodes"": [
            {
              ""Id"": ""edge-node-1"",
              ""Name"": ""Node 1"",
              ""BaseUrl"": ""http://127.0.0.1:5100"",
              ""RouteToken"": ""tok1"",
              ""IsEnabled"": true
            }
          ]
        }";

        string configPath = CreateTempConfigFile(initialJson);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: true)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        Assert.Single(monitor.CurrentValue.VerifierNodes);

        // Update file dynamically
        string updatedJson = @"
        {
          ""VerifierNodes"": [
            {
              ""Id"": ""edge-node-1"",
              ""Name"": ""Node 1"",
              ""BaseUrl"": ""http://127.0.0.1:5100"",
              ""RouteToken"": ""tok1"",
              ""IsEnabled"": true
            },
            {
              ""Id"": ""edge-node-2"",
              ""Name"": ""Node 2"",
              ""BaseUrl"": ""http://127.0.0.1:5200"",
              ""RouteToken"": ""tok2"",
              ""IsEnabled"": true
            }
          ]
        }";

        File.WriteAllText(configPath, updatedJson);

        bool updated = await WaitForConditionAsync(() => monitor.CurrentValue.VerifierNodes.Count == 2);
        Assert.True(updated, "Configuration should reload dynamically without process restart");
        Assert.Contains(monitor.CurrentValue.VerifierNodes, n => n.Id == "edge-node-2");
    }

    [Fact]
    public async Task T1_F5_03_NodesOptions_ModifyNodeProperties_UpdatesInMemory()
    {
        string initialJson = @"
        {
          ""VerifierNodes"": [
            {
              ""Id"": ""edge-node-1"",
              ""RouteToken"": ""old-token"",
              ""IsEnabled"": true
            }
          ]
        }";

        string configPath = CreateTempConfigFile(initialJson);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: true)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        Assert.Equal("old-token", monitor.CurrentValue.VerifierNodes[0].RouteToken);

        string updatedJson = @"
        {
          ""VerifierNodes"": [
            {
              ""Id"": ""edge-node-1"",
              ""RouteToken"": ""new-token"",
              ""IsEnabled"": true
            }
          ]
        }";

        File.WriteAllText(configPath, updatedJson);

        bool updated = await WaitForConditionAsync(() =>
            monitor.CurrentValue.VerifierNodes.FirstOrDefault()?.RouteToken == "new-token");

        Assert.True(updated);
        Assert.Equal("new-token", monitor.CurrentValue.VerifierNodes[0].RouteToken);
    }

    [Fact]
    public async Task T1_F5_04_NodesOptions_DisableNode_TakesEffectImmediately()
    {
        string initialJson = @"
        {
          ""VerifierNodes"": [
            {
              ""Id"": ""edge-node-1"",
              ""IsEnabled"": true
            }
          ]
        }";

        string configPath = CreateTempConfigFile(initialJson);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: true)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        Assert.True(monitor.CurrentValue.VerifierNodes[0].IsEnabled);

        string updatedJson = @"
        {
          ""VerifierNodes"": [
            {
              ""Id"": ""edge-node-1"",
              ""IsEnabled"": false
            }
          ]
        }";

        File.WriteAllText(configPath, updatedJson);

        bool updated = await WaitForConditionAsync(() =>
            !monitor.CurrentValue.VerifierNodes[0].IsEnabled);

        Assert.True(updated);
        var activeNodes = monitor.CurrentValue.VerifierNodes.Where(n => n.IsEnabled).ToList();
        Assert.Empty(activeNodes);
    }

    [Fact]
    public void T1_F5_05_NodesOptions_MissingNodesJson_DefaultsGracefully()
    {
        string nonExistentPath = Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.json");

        var config = new ConfigurationBuilder()
            .AddJsonFile(nonExistentPath, optional: true, reloadOnChange: false)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        var options = monitor.CurrentValue;

        Assert.NotNull(options);
        Assert.NotNull(options.VerifierNodes);
        Assert.Empty(options.VerifierNodes);
    }
}
