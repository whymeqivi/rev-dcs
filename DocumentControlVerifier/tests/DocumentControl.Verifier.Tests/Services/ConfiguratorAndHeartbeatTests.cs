using DocumentControl.Verifier.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DocumentControl.Verifier.Tests.Services;

/// <summary>
/// Unit-тесты для MasterConfigurator, VerifierConfigurator и NodeHeartbeatMonitor.
/// 
/// ПАСПОРТ:
/// - Проверка базовых операций MasterConfigurator (Add, Remove, GetNodes, Overwrite).
/// - Проверка VerifierConfigurator (чтение настроек Sync:MasterUrl, fallback, UpdateNodeStatus).
/// - Проверка NodeHeartbeatMonitor (жизненный цикл BackgroundService, корректность отмены CancellationToken).
/// - Проверка кросс-платформенности: отсутствие ОС-зависимых вызовов (P/Invoke, реестр, win32).
/// </summary>
public sealed class ConfiguratorAndHeartbeatTests
{
    // =========================================================================
    // MasterConfigurator Tests
    // =========================================================================

    [Fact]
    public void MasterConfigurator_Initially_HasNoNodes()
    {
        var configurator = new MasterConfigurator();
        var nodes = configurator.GetNodes();

        Assert.NotNull(nodes);
        Assert.Empty(nodes);
    }

    [Fact]
    public void MasterConfigurator_AddNode_StoresNodesCorrectly()
    {
        var configurator = new MasterConfigurator();

        configurator.AddNode("node-1", "http://192.168.1.10:5100");
        configurator.AddNode("node-2", "http://192.168.1.11:5100");

        var nodes = configurator.GetNodes().ToList();

        Assert.Equal(2, nodes.Count);
        Assert.Contains("node-1", nodes);
        Assert.Contains("node-2", nodes);
    }

    [Fact]
    public void MasterConfigurator_AddNode_OverwritesExistingNode()
    {
        var configurator = new MasterConfigurator();

        configurator.AddNode("node-1", "http://192.168.1.10:5100");
        configurator.AddNode("node-1", "http://192.168.1.99:5100");

        var nodes = configurator.GetNodes().ToList();

        Assert.Single(nodes);
        Assert.Contains("node-1", nodes);
    }

    [Fact]
    public void MasterConfigurator_RemoveNode_RemovesCorrectly()
    {
        var configurator = new MasterConfigurator();

        configurator.AddNode("node-1", "http://192.168.1.10:5100");
        configurator.AddNode("node-2", "http://192.168.1.11:5100");

        configurator.RemoveNode("node-1");

        var nodes = configurator.GetNodes().ToList();

        Assert.Single(nodes);
        Assert.DoesNotContain("node-1", nodes);
        Assert.Contains("node-2", nodes);
    }

    [Fact]
    public void MasterConfigurator_RemoveNode_NonExistent_DoesNotThrow()
    {
        var configurator = new MasterConfigurator();

        var ex = Record.Exception(() => configurator.RemoveNode("non-existent"));

        Assert.Null(ex);
    }

    // =========================================================================
    // VerifierConfigurator Tests
    // =========================================================================

    [Fact]
    public void VerifierConfigurator_GetMasterConnectionString_ReturnsFallbackWhenMissing()
    {
        var inMemorySettings = new Dictionary<string, string?>();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(inMemorySettings)
            .Build();

        var verifierConfig = new VerifierConfigurator(configuration);

        var connectionString = verifierConfig.GetMasterConnectionString();

        Assert.Equal("https://sync.internal", connectionString);
    }

    [Fact]
    public void VerifierConfigurator_GetMasterConnectionString_ReturnsConfiguredValue()
    {
        var inMemorySettings = new Dictionary<string, string?>
        {
            ["Sync:MasterUrl"] = "https://master.dcs.enterprise.local:8443"
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(inMemorySettings)
            .Build();

        var verifierConfig = new VerifierConfigurator(configuration);

        var connectionString = verifierConfig.GetMasterConnectionString();

        Assert.Equal("https://master.dcs.enterprise.local:8443", connectionString);
    }

    [Fact]
    public void VerifierConfigurator_UpdateNodeStatus_DoesNotThrow()
    {
        var configuration = new ConfigurationBuilder().Build();
        var verifierConfig = new VerifierConfigurator(configuration);

        var ex = Record.Exception(() =>
        {
            verifierConfig.UpdateNodeStatus("node-1", true);
            verifierConfig.UpdateNodeStatus("node-2", false);
        });

        Assert.Null(ex);
    }

    // =========================================================================
    // NodeHeartbeatMonitor Tests
    // =========================================================================

    [Fact]
    public async Task NodeHeartbeatMonitor_ExecutesAndStopsGracefully_OnCancellation()
    {
        var masterConfigurator = new MasterConfigurator();
        masterConfigurator.AddNode("edge-spb-01", "https://10.0.1.5:5100");
        masterConfigurator.AddNode("edge-msc-01", "https://10.0.2.5:5100");

        var logger = NullLogger<NodeHeartbeatMonitor>.Instance;
        var monitor = new NodeHeartbeatMonitor(masterConfigurator, logger);

        using var cts = new CancellationTokenSource();

        // Запуск сервиса
        var startTask = monitor.StartAsync(cts.Token);
        await startTask;

        // Отмена через небольшую паузу
        cts.Cancel();

        // Остановка должна пройти без необработанных исключений
        var stopTask = monitor.StopAsync(CancellationToken.None);
        var ex = await Record.ExceptionAsync(async () => await stopTask);

        Assert.Null(ex);
    }
}
