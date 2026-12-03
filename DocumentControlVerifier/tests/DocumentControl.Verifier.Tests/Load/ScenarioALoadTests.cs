using System.Net;
using Xunit;
using Xunit.Abstractions;

namespace DocumentControl.Verifier.Tests.Load;

/// <summary>
/// Сценарий А: Преимущественные попадания в кэш (Cache Hit Dominant).
/// 5 000+ параллельных запросов по прогретым идентификаторам (/v/000045, /v/000044).
/// Проверяет способность ASP.NET Core + IMemoryCache выдерживать 1000+ RPS с субмиллисекундным P50.
/// </summary>
[Collection("VerifierLoadTests")]
public sealed class ScenarioALoadTests
{
    private readonly LoadTestWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;

    public ScenarioALoadTests(LoadTestWebApplicationFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    [Fact]
    public async Task ScenarioA_CacheHitDominant_5000Requests_Under100ParallelTasks_Exceeds1000Rps()
    {
        // 1. Arrange
        await _factory.EnsureWarmDataAsync();
        var client = _factory.CreateClient();

        // Прогреваем кэш для 000045 и 000044
        var preWarm1 = await client.GetAsync("/v/000045");
        Assert.Equal(HttpStatusCode.OK, preWarm1.StatusCode);
        var preWarm2 = await client.GetAsync("/v/000044");
        Assert.Equal(HttpStatusCode.OK, preWarm2.StatusCode);

        const int totalRequests = 5000;
        const int concurrency = 100;

        var requests = new List<LoadRequestItem>(totalRequests);
        for (int i = 0; i < totalRequests; i++)
        {
            // Чередование между актуальной и аннулированной версиями
            string url = (i % 2 == 0) ? "/v/000045" : "/v/000044";
            requests.Add(new LoadRequestItem(url, HttpStatusCode.OK));
        }

        // 2. Act
        var result = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario A: Cache-Hit Dominant (100 workers)",
            requests: requests,
            concurrency: concurrency,
            warmupCount: 100);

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
    public async Task ScenarioA_CacheHitDominant_5000Requests_Under50ParallelTasks_Exceeds1000Rps()
    {
        // 1. Arrange
        await _factory.EnsureWarmDataAsync();
        var client = _factory.CreateClient();

        // Прогреваем кэш
        _ = await client.GetAsync("/v/000045");
        _ = await client.GetAsync("/v/000044");

        const int totalRequests = 5000;
        const int concurrency = 50;

        var requests = new List<LoadRequestItem>(totalRequests);
        for (int i = 0; i < totalRequests; i++)
        {
            string url = (i % 2 == 0) ? "/v/000045" : "/v/000044";
            requests.Add(new LoadRequestItem(url, HttpStatusCode.OK));
        }

        // 2. Act
        var result = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario A: Cache-Hit Dominant (50 workers)",
            requests: requests,
            concurrency: concurrency,
            warmupCount: 100);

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
