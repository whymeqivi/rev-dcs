using System.Globalization;
using System.Net;
using System.Text;
using Xunit;
using Xunit.Abstractions;

namespace DocumentControl.Verifier.Tests.Load;

/// <summary>
/// Комплексный сводный бенчмарк-сьют этапа Stage 4.
/// Запускает все сценарии нагрузки (A, B, C) под 50 и 100 параллельными воркерами,
/// формирует единую сравнительную матрицу метрик и верифицирует целевой SLA (RPS >= 1000, 0% ошибок, 0 блокировок).
/// </summary>
[Collection("VerifierLoadTests")]
public sealed class BenchmarkSuiteTests
{
    private readonly LoadTestWebApplicationFactory _factory;
    private readonly ITestOutputHelper _output;

    public BenchmarkSuiteTests(LoadTestWebApplicationFactory factory, ITestOutputHelper output)
    {
        _factory = factory;
        _output = output;
    }

    [Fact]
    public async Task Run_Complete_Stage4_Benchmark_Suite()
    {
        var client = _factory.CreateClient();
        var results = new List<LoadBenchmarkResult>();

        // ══════════════════════════════════════════════════════════════════════════
        // 1. Сценарий A: Cache Hit Dominant (5 000 запросов, 50 и 100 воркеров)
        // ══════════════════════════════════════════════════════════════════════════
        await _factory.EnsureWarmDataAsync();
        _ = await client.GetAsync("/v/000045");
        _ = await client.GetAsync("/v/000044");

        const int scenarioACount = 5000;
        var requestsA = new List<LoadRequestItem>(scenarioACount);
        for (int i = 0; i < scenarioACount; i++)
        {
            string url = (i % 2 == 0) ? "/v/000045" : "/v/000044";
            requestsA.Add(new LoadRequestItem(url, HttpStatusCode.OK));
        }

        var resultA50 = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario A: Cache-Hit Dominant (50 workers)",
            requests: requestsA,
            concurrency: 50,
            warmupCount: 100);
        results.Add(resultA50);

        var resultA100 = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario A: Cache-Hit Dominant (100 workers)",
            requests: requestsA,
            concurrency: 100,
            warmupCount: 100);
        results.Add(resultA100);

        // ══════════════════════════════════════════════════════════════════════════
        // 2. Сценарий B: Pure SQLite DB Reading (5 000 уникальных холодных ID)
        // ══════════════════════════════════════════════════════════════════════════
        const int scenarioBCount = 5000;
        const int scenarioBStartId50 = 410001;
        await _factory.SeedBatchAsync(scenarioBStartId50, scenarioBCount);

        var requestsB50 = new List<LoadRequestItem>(scenarioBCount);
        for (int i = 0; i < scenarioBCount; i++)
        {
            int id = scenarioBStartId50 + i;
            requestsB50.Add(new LoadRequestItem($"/v/{id:D6}", HttpStatusCode.OK));
        }

        var resultB50 = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario B: Pure SQLite DB Reading (50 workers)",
            requests: requestsB50,
            concurrency: 50,
            warmupCount: 50);
        results.Add(resultB50);

        const int scenarioBStartId100 = 420001;
        await _factory.SeedBatchAsync(scenarioBStartId100, scenarioBCount);

        var requestsB100 = new List<LoadRequestItem>(scenarioBCount);
        for (int i = 0; i < scenarioBCount; i++)
        {
            int id = scenarioBStartId100 + i;
            requestsB100.Add(new LoadRequestItem($"/v/{id:D6}", HttpStatusCode.OK));
        }

        var resultB100 = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario B: Pure SQLite DB Reading (100 workers)",
            requests: requestsB100,
            concurrency: 100,
            warmupCount: 50);
        results.Add(resultB100);

        // ══════════════════════════════════════════════════════════════════════════
        // 3. Сценарий C: Mixed Traffic (60% warm, 20% cold, 10% 404, 10% 400)
        // ══════════════════════════════════════════════════════════════════════════
        const int scenarioCCount = 5000;
        const int scenarioCColdStart50 = 510001;
        const int scenarioCColdCount = 1000;
        await _factory.SeedBatchAsync(scenarioCColdStart50, scenarioCColdCount);

        var requestsC50 = BuildMixedRequests(scenarioCCount, scenarioCColdStart50, scenarioCColdCount, 980000);
        var resultC50 = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario C: Mixed Traffic (50 workers)",
            requests: requestsC50,
            concurrency: 50,
            warmupCount: 100);
        results.Add(resultC50);

        const int scenarioCColdStart100 = 520001;
        await _factory.SeedBatchAsync(scenarioCColdStart100, scenarioCColdCount);

        var requestsC100 = BuildMixedRequests(scenarioCCount, scenarioCColdStart100, scenarioCColdCount, 985000);
        var resultC100 = await LoadTestRunner.ExecuteAsync(
            client,
            scenarioName: "Scenario C: Mixed Traffic (100 workers)",
            requests: requestsC100,
            concurrency: 100,
            warmupCount: 100);
        results.Add(resultC100);

        // ══════════════════════════════════════════════════════════════════════════
        // Форматирование сводной матрицы результатов
        // ══════════════════════════════════════════════════════════════════════════
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("╔═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════╗");
        sb.AppendLine("║                               STAGE 4: HIGH-CONCURRENCY LOAD TESTING BENCHMARK REPORT                                         ║");
        sb.AppendLine("║ Target SLA: 1000+ RPS | 0% Error Rate | 0 SQLite Lock Contention | Concurrency: 50 & 100 Parallel Tasks                         ║");
        sb.AppendLine("╚═════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════════╝");
        sb.AppendLine();
        sb.AppendLine(LoadBenchmarkResult.MarkdownHeader());
        foreach (var r in results)
        {
            sb.AppendLine(r.ToMarkdownRow());
        }
        sb.AppendLine();

        string summary = sb.ToString();
        _output.WriteLine(summary);
        Console.WriteLine(summary);

        // ══════════════════════════════════════════════════════════════════════════
        // Верификация всех SLA критериев
        // ══════════════════════════════════════════════════════════════════════════
        foreach (var r in results)
        {
            Assert.True(r.RPS >= 1000.0, $"Scenario {r.ScenarioName} failed RPS SLA: {r.RPS:F1} < 1000");
            Assert.Equal(0, r.ErrorCount);
            Assert.Equal(0.0, r.ErrorRatePercent);
            Assert.Equal(0, r.SqliteLockErrors);
        }
    }

    private static List<LoadRequestItem> BuildMixedRequests(int totalRequests, int coldStartId, int coldCount, int notFoundStartId)
    {
        string[] invalidPayloads = ["/v/invalid", "/v/abc", "/v/0", "/v/-10", "/v/2147483648", "/v/..%2f..", "/v/bad_id", "/v/000000"];
        var list = new List<LoadRequestItem>(totalRequests);

        for (int i = 0; i < totalRequests; i++)
        {
            int bucket = i % 10;
            if (bucket < 6)
            {
                // 60% — Warm (Cache Hit)
                string warmUrl = (i % 2 == 0) ? "/v/000045" : "/v/000044";
                list.Add(new LoadRequestItem(warmUrl, HttpStatusCode.OK));
            }
            else if (bucket < 8)
            {
                // 20% — Cold (SQLite Read)
                int coldId = coldStartId + (i % coldCount);
                list.Add(new LoadRequestItem($"/v/{coldId:D6}", HttpStatusCode.OK));
            }
            else if (bucket == 8)
            {
                // 10% — Not Found (404)
                int notFoundId = notFoundStartId + (i % 500);
                list.Add(new LoadRequestItem($"/v/{notFoundId:D6}", HttpStatusCode.NotFound));
            }
            else
            {
                // 10% — Invalid (400)
                string invalidUrl = invalidPayloads[(i / 10) % invalidPayloads.Length];
                list.Add(new LoadRequestItem(invalidUrl, HttpStatusCode.BadRequest));
            }
        }

        return list;
    }
}
