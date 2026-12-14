using System.Net;
using Xunit;
using Xunit.Abstractions;

namespace DocumentControl.Verifier.Tests.Load;

/// <summary>
/// Сценарий C: Смешанный реалистичный трафик (Mixed Traffic).
/// Распределение запросов:
/// - 60% валидные прогретые запросы (Cache hits: /v/000045, /v/000044) → 200 OK
/// - 20% валидные холодные запросы (Cache misses / SQLite reading: уникальные ID) → 200 OK
/// - 10% несуществующие идентификаторы (Брутфорс / Scrape 404: /v/990xxx) → 404 Not Found
/// - 10% невалидный ввод (Фаззинг / Path Traversal / Injection: /v/invalid, /v/abc) → 400 Bad Request
/// </summary>
[Collection("VerifierLoadTests")]
public sealed class ScenarioCLoadTests
{
    private readonly LoadTestWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;

    public ScenarioCLoadTests(LoadTestWebApplicationFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    [Fact]
    public async Task ScenarioC_MixedTraffic_5000Requests_Under100ParallelTasks_Exceeds1000Rps()
    {
        // 1. Arrange
        await _factory.EnsureWarmDataAsync();

        const int totalRequests = 5000;
        const int coldStartId = 300001;
        const int coldCount = 1000;
        const int concurrency = 100;

        await _factory.SeedBatchAsync(coldStartId, coldCount);
        var client = _factory.CreateClient();

        // Прогреваем кэш для warm-запросов
        _ = await client.GetAsync("/v/000045");
        _ = await client.GetAsync("/v/000044");

        var requests = GenerateMixedRequests(totalRequests, coldStartId, coldCount);

        // 2. Act
        var result = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario C: Mixed Traffic (100 workers)",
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
    public async Task ScenarioC_MixedTraffic_5000Requests_Under50ParallelTasks_Exceeds1000Rps()
    {
        // 1. Arrange
        await _factory.EnsureWarmDataAsync();

        const int totalRequests = 5000;
        const int coldStartId = 310001;
        const int coldCount = 1000;
        const int concurrency = 50;

        await _factory.SeedBatchAsync(coldStartId, coldCount);
        var client = _factory.CreateClient();

        _ = await client.GetAsync("/v/000045");
        _ = await client.GetAsync("/v/000044");

        var requests = GenerateMixedRequests(totalRequests, coldStartId, coldCount);

        // 2. Act
        var result = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario C: Mixed Traffic (50 workers)",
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

    private static List<LoadRequestItem> GenerateMixedRequests(int totalRequests, int coldStartId, int coldCount)
    {
        string[] invalidPayloads =
        [
            "/v/invalid",
            "/v/abc",
            "/v/0",
            "/v/-10",
            "/v/2147483648",
            "/v/..%2f..",
            "/v/bad_id",
            "/v/000000"
        ];

        var requests = new List<LoadRequestItem>(totalRequests);

        for (int i = 0; i < totalRequests; i++)
        {
            int bucket = i % 10;
            if (bucket < 6)
            {
                // 60% — Валидные теплые (Cache Hit) → 200 OK
                string warmUrl = (i % 2 == 0) ? "/v/000045" : "/v/000044";
                requests.Add(new LoadRequestItem(warmUrl, HttpStatusCode.OK));
            }
            else if (bucket < 8)
            {
                // 20% — Валидные холодные (Cache Miss / SQLite WAL) → 200 OK
                int coldId = coldStartId + (i % coldCount);
                requests.Add(new LoadRequestItem($"/v/{coldId:D6}", HttpStatusCode.OK));
            }
            else if (bucket == 8)
            {
                // 10% — Несуществующие ID (404 Not Found)
                int notFoundId = 990000 + (i % 500);
                requests.Add(new LoadRequestItem($"/v/{notFoundId:D6}", HttpStatusCode.NotFound));
            }
            else
            {
                // 10% — Невалидный ввод / фаззинг (400 Bad Request)
                string invalidUrl = invalidPayloads[(i / 10) % invalidPayloads.Length];
                requests.Add(new LoadRequestItem(invalidUrl, HttpStatusCode.BadRequest));
            }
        }

        return requests;
    }
}
