using System.Net;
using Xunit;
using Xunit.Abstractions;

namespace DocumentControl.Verifier.Tests.Load;

/// <summary>
/// Сценарий B: Чистое чтение SQLite WAL при обходе кэша (Pure SQLite DB Reading / Cache Misses).
/// Параллельные запросы по уникальным идентификаторам, каждый из которых гарантирует Cache Miss
/// и прямое выполнение параметризованного SELECT к SQLite БД.
/// Тестирует масштабируемость SQLite WAL и пула соединений под 50–100 параллельными задачами.
/// </summary>
[Collection("VerifierLoadTests")]
public sealed class ScenarioBLoadTests
{
    private readonly LoadTestWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;

    public ScenarioBLoadTests(LoadTestWebApplicationFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    [Fact]
    public async Task ScenarioB_PureSqliteReading_5000UniqueColdIds_Under100ParallelTasks_Exceeds1000Rps()
    {
        // 1. Arrange: Заполняем БД 5 000 уникальными записями (диапазон 100001 - 105000)
        const int totalRequests = 5000;
        const int startId = 100001;
        const int concurrency = 100;

        await _factory.SeedBatchAsync(startId, totalRequests);
        var client = _factory.CreateClient();

        // Формируем список запросов, где каждый ID уникален -> 100% cache misses -> 100% SQLite WAL SELECTs
        var requests = new List<LoadRequestItem>(totalRequests);
        for (int i = 0; i < totalRequests; i++)
        {
            int id = startId + i;
            requests.Add(new LoadRequestItem($"/v/{id:D6}", HttpStatusCode.OK));
        }

        // 2. Act
        var result = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario B: Pure SQLite DB Reading (100 workers)",
            requests: requests,
            concurrency: concurrency,
            warmupCount: 50);

        // 3. Output
        string tableHeader = LoadBenchmarkResult.MarkdownHeader();
        string tableRow = result.ToMarkdownRow();
        string summary = $"\n{tableHeader}\n{tableRow}\n";

        _output.WriteLine(summary);
        Console.WriteLine(summary);

        // 4. Assert
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(0.0, result.ErrorRatePercent);
        Assert.Equal(0, result.SqliteLockErrors);
        Assert.Equal(totalRequests, result.SuccessCount);
        Assert.True(result.RPS >= 1000.0, $"RPS should be >= 1000, but was {result.RPS:F1}");
    }

    [Fact]
    public async Task ScenarioB_PureSqliteReading_5000UniqueColdIds_Under50ParallelTasks_Exceeds1000Rps()
    {
        // 1. Arrange: Заполняем БД 5 000 новыми уникальными записями (диапазон 200001 - 205000)
        const int totalRequests = 5000;
        const int startId = 200001;
        const int concurrency = 50;

        await _factory.SeedBatchAsync(startId, totalRequests);
        var client = _factory.CreateClient();

        var requests = new List<LoadRequestItem>(totalRequests);
        for (int i = 0; i < totalRequests; i++)
        {
            int id = startId + i;
            requests.Add(new LoadRequestItem($"/v/{id:D6}", HttpStatusCode.OK));
        }

        // 2. Act
        var result = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario B: Pure SQLite DB Reading (50 workers)",
            requests: requests,
            concurrency: concurrency,
            warmupCount: 50);

        // 3. Output
        string tableHeader = LoadBenchmarkResult.MarkdownHeader();
        string tableRow = result.ToMarkdownRow();
        string summary = $"\n{tableHeader}\n{tableRow}\n";

        _output.WriteLine(summary);
        Console.WriteLine(summary);

        // 4. Assert
        Assert.Equal(0, result.ErrorCount);
        Assert.Equal(0.0, result.ErrorRatePercent);
        Assert.Equal(0, result.SqliteLockErrors);
        Assert.Equal(totalRequests, result.SuccessCount);
        Assert.True(result.RPS >= 1000.0, $"RPS should be >= 1000, but was {result.RPS:F1}");
    }
}
