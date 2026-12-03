using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DocumentControl.Tests.Configuration;

/// <summary>
/// Comprehensive unit and integration tests for VerifierNodesOptions, VerifierNodeConfig,
/// JSON schema binding, model validation, and runtime live-reloading via IOptionsMonitor.
/// </summary>
public sealed class VerifierNodesOptionsTests : IDisposable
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
                // Ignore cleanup errors for temporary test files
            }
        }
    }

    private static async Task<bool> WaitForConditionAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition())
            {
                return true;
            }
            await Task.Delay(50);
        }
        return condition();
    }

    [Fact]
    public void Binding_FromJsonSchema_MapsAllPropertiesAccurately()
    {
        string json = """
        {
          "VerifierNodes": [
            {
              "Id": "edge-default",
              "Name": "Local Verifier Edge Node",
              "BaseUrl": "http://127.0.0.1:5100",
              "RouteToken": "sec-e4b7891f",
              "HealthRouteToken": "hlt-a1c2345e",
              "IsEnabled": true,
              "TimeoutSeconds": 15
            }
          ]
        }
        """;

        string configPath = CreateTempConfigFile(json);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: false)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        var options = monitor.CurrentValue;

        Assert.NotNull(options);
        Assert.Single(options.VerifierNodes);

        var node = options.VerifierNodes[0];
        Assert.Equal("edge-default", node.Id);
        Assert.Equal("Local Verifier Edge Node", node.Name);
        Assert.Equal("http://127.0.0.1:5100", node.BaseUrl);
        Assert.Equal("sec-e4b7891f", node.RouteToken);
        Assert.Equal("hlt-a1c2345e", node.HealthRouteToken);
        Assert.True(node.IsEnabled);
        Assert.Equal(15, node.TimeoutSeconds);
        Assert.Equal(15, node.EffectiveTimeoutSeconds);
    }

    [Fact]
    public void Binding_MultipleNodes_PreservesCountAndOrder()
    {
        string json = """
        {
          "VerifierNodes": [
            { "Id": "node-1", "Name": "Primary", "IsEnabled": true },
            { "Id": "node-2", "Name": "Secondary", "IsEnabled": false },
            { "Id": "node-3", "Name": "Tertiary", "IsEnabled": true }
          ]
        }
        """;

        string configPath = CreateTempConfigFile(json);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: false)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        var nodes = monitor.CurrentValue.VerifierNodes;

        Assert.Equal(3, nodes.Count);
        Assert.Equal("node-1", nodes[0].Id);
        Assert.Equal("node-2", nodes[1].Id);
        Assert.Equal("node-3", nodes[2].Id);
    }

    [Fact]
    public void Binding_GetActiveNodes_FiltersOutDisabledNodes()
    {
        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "node-1", IsEnabled = true },
                new() { Id = "node-2", IsEnabled = false },
                new() { Id = "node-3", IsEnabled = true },
                new() { Id = "node-4", IsEnabled = false }
            }
        };

        var active = options.GetActiveNodes().ToList();

        Assert.Equal(2, active.Count);
        Assert.Contains(active, n => n.Id == "node-1");
        Assert.Contains(active, n => n.Id == "node-3");
    }

    [Fact]
    public void Binding_GetNodeById_CaseInsensitiveMatch()
    {
        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "Edge-Node-ALPHA", Name = "Alpha Node" },
                new() { Id = "edge-node-beta", Name = "Beta Node" }
            }
        };

        var found1 = options.GetNodeById("edge-node-alpha");
        var found2 = options.GetNodeById("EDGE-NODE-BETA");
        var missing = options.GetNodeById("non-existent");

        Assert.NotNull(found1);
        Assert.Equal("Alpha Node", found1.Name);

        Assert.NotNull(found2);
        Assert.Equal("Beta Node", found2.Name);

        Assert.Null(missing);
    }

    [Fact]
    public void Binding_TryGetNode_ReturnsExpectedBooleanAndNode()
    {
        var options = new VerifierNodesOptions
        {
            VerifierNodes = new List<VerifierNodeConfig>
            {
                new() { Id = "edge-1", Name = "Edge 1" }
            }
        };

        bool found = options.TryGetNode("edge-1", out var node);
        bool notFound = options.TryGetNode("edge-99", out var missing);

        Assert.True(found);
        Assert.NotNull(node);
        Assert.Equal("Edge 1", node.Name);

        Assert.False(notFound);
        Assert.Null(missing);
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(30, 30)]
    [InlineData(0, 10)]
    [InlineData(-5, 10)]
    [InlineData(-100, 10)]
    public void TimeoutClamping_NegativeOrZero_DefaultsToTenSeconds(int configured, int expectedEffective)
    {
        var node = new VerifierNodeConfig
        {
            Id = "node-timeout-test",
            TimeoutSeconds = configured
        };

        Assert.Equal(expectedEffective, node.EffectiveTimeoutSeconds);
    }

    [Fact]
    public void Validation_ValidNodeConfig_YieldsZeroErrors()
    {
        var node = new VerifierNodeConfig
        {
            Id = "valid-node",
            BaseUrl = "http://127.0.0.1:5100",
            IsEnabled = true
        };

        var context = new ValidationContext(node);
        var results = new List<ValidationResult>();

        bool isValid = Validator.TryValidateObject(node, context, results, validateAllProperties: true);

        Assert.True(isValid);
        Assert.Empty(results);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void Validation_EmptyOrWhitespaceId_YieldsValidationError(string? invalidId)
    {
        var node = new VerifierNodeConfig
        {
            Id = invalidId!,
            BaseUrl = "http://127.0.0.1:5100",
            IsEnabled = true
        };

        var context = new ValidationContext(node);
        var results = new List<ValidationResult>();

        bool isValid = Validator.TryValidateObject(node, context, results, validateAllProperties: true);

        Assert.False(isValid);
        Assert.Contains(results, r => r.MemberNames.Contains(nameof(VerifierNodeConfig.Id)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    [InlineData("not-a-valid-uri")]
    [InlineData("ftp://files.example.com")]
    public void Validation_EnabledNodeWithInvalidBaseUrl_YieldsValidationError(string? invalidUrl)
    {
        var node = new VerifierNodeConfig
        {
            Id = "test-node",
            BaseUrl = invalidUrl!,
            IsEnabled = true
        };

        var context = new ValidationContext(node);
        var results = new List<ValidationResult>();

        bool isValid = Validator.TryValidateObject(node, context, results, validateAllProperties: true);

        Assert.False(isValid);
        Assert.Contains(results, r => r.MemberNames.Contains(nameof(VerifierNodeConfig.BaseUrl)));
    }

    [Fact]
    public void Validation_DisabledNodeWithEmptyBaseUrl_IsValid()
    {
        // When node is disabled, it does not require a valid BaseUrl
        var node = new VerifierNodeConfig
        {
            Id = "disabled-node",
            BaseUrl = "",
            IsEnabled = false
        };

        var context = new ValidationContext(node);
        var results = new List<ValidationResult>();

        bool isValid = Validator.TryValidateObject(node, context, results, validateAllProperties: true);

        Assert.True(isValid);
        Assert.Empty(results);
    }

    [Fact]
    public async Task DynamicReload_FileModifiedAtRuntime_UpdatesOptionsMonitorWithoutRestart()
    {
        string initialJson = """
        {
          "VerifierNodes": [
            {
              "Id": "edge-node-1",
              "Name": "Edge Node 1",
              "BaseUrl": "http://127.0.0.1:5100",
              "RouteToken": "tok-1",
              "IsEnabled": true
            }
          ]
        }
        """;

        string configPath = CreateTempConfigFile(initialJson);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: true)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();
        Assert.Single(monitor.CurrentValue.VerifierNodes);
        Assert.Equal("edge-node-1", monitor.CurrentValue.VerifierNodes[0].Id);

        // Update file on disk at runtime
        string updatedJson = """
        {
          "VerifierNodes": [
            {
              "Id": "edge-node-1",
              "Name": "Edge Node 1",
              "BaseUrl": "http://127.0.0.1:5100",
              "RouteToken": "tok-1",
              "IsEnabled": true
            },
            {
              "Id": "edge-node-2",
              "Name": "Edge Node 2 (Dynamically Added)",
              "BaseUrl": "http://127.0.0.1:5200",
              "RouteToken": "tok-2",
              "IsEnabled": true
            }
          ]
        }
        """;

        File.WriteAllText(configPath, updatedJson);

        bool updated = await WaitForConditionAsync(() => monitor.CurrentValue.VerifierNodes.Count == 2);
        Assert.True(updated, "Configuration should reload dynamically via IOptionsMonitor without process restart");

        var nodes = monitor.CurrentValue.VerifierNodes;
        Assert.Equal(2, nodes.Count);
        Assert.Contains(nodes, n => n.Id == "edge-node-2");
    }

    [Fact]
    public async Task DynamicReload_OnChangeCallback_TriggersWhenFileModified()
    {
        string initialJson = """
        {
          "VerifierNodes": [
            { "Id": "edge-node-1", "IsEnabled": true }
          ]
        }
        """;

        string configPath = CreateTempConfigFile(initialJson);

        var config = new ConfigurationBuilder()
            .AddJsonFile(configPath, optional: true, reloadOnChange: true)
            .Build();

        var services = new ServiceCollection();
        services.Configure<VerifierNodesOptions>(config);
        using var sp = services.BuildServiceProvider();

        var monitor = sp.GetRequiredService<IOptionsMonitor<VerifierNodesOptions>>();

        int changeNotificationCount = 0;
        using var subscription = monitor.OnChange((options, name) =>
        {
            Interlocked.Increment(ref changeNotificationCount);
        });

        // Write modification to file
        string modifiedJson = """
        {
          "VerifierNodes": [
            { "Id": "edge-node-1", "IsEnabled": false }
          ]
        }
        """;

        File.WriteAllText(configPath, modifiedJson);

        bool notified = await WaitForConditionAsync(() => Volatile.Read(ref changeNotificationCount) > 0);
        Assert.True(notified, "OnChange listener should be notified when nodes.json changes on disk");
        Assert.False(monitor.CurrentValue.VerifierNodes[0].IsEnabled);
    }

    [Fact]
    public void DynamicReload_OptionalMissingFile_DefaultsToEmptyListWithoutCrash()
    {
        string nonExistentPath = Path.Combine(Path.GetTempPath(), $"missing_nodes_{Guid.NewGuid():N}.json");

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
        Assert.Empty(options.GetActiveNodes());
    }

    [Fact]
    public void DynamicReload_EmptyJsonObject_DefaultsGracefully()
    {
        string emptyJsonPath = CreateTempConfigFile("{}");

        var config = new ConfigurationBuilder()
            .AddJsonFile(emptyJsonPath, optional: true, reloadOnChange: false)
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
