using System.Diagnostics;
using System.Net;
using Microsoft.Data.Sqlite;

namespace DocumentControl.Verifier.Tests.Load;

/// <summary>
/// Описание отдельного запроса для нагрузочного раннера.
/// </summary>
public readonly record struct LoadRequestItem(string Url, HttpStatusCode ExpectedStatus);

/// <summary>
/// Высокопроизводительный раннер для нагрузочного тестирования HTTP-эндпоинтов ASP.NET Core.
/// Измеряет latency с точностью до микросекунд (Stopwatch.GetTimestamp), вычисляет перцентили (P50, P95, P99)
/// и контролирует отсутствие SQLite lock-ошибок.
/// </summary>
public static class LoadTestRunner
{
    public static async Task<LoadBenchmarkResult> ExecuteAsync(
        HttpClient client,
        string scenarioName,
        IReadOnlyList<LoadRequestItem> requests,
        int concurrency,
        int warmupCount = 100)
    {
        int totalRequests = requests.Count;
        if (totalRequests == 0)
            throw new ArgumentException("Requests list cannot be empty", nameof(requests));

        // 1. Warm-up Phase: прогрев JIT, HttpClient пула, ViewEngine и SQLite connection pool
        if (warmupCount > 0)
        {
            var warmupItems = requests.Take(Math.Min(warmupCount, totalRequests)).ToList();
            await Parallel.ForEachAsync(warmupItems, new ParallelOptions { MaxDegreeOfParallelism = Math.Min(concurrency, 10) }, async (item, ct) =>
            {
                try
                {
                    using var res = await client.GetAsync(item.Url, ct);
                    _ = await res.Content.ReadAsByteArrayAsync(ct);
                }
                catch
                {
                    // Игнорируем в фазе прогрева
                }
            });
        }

        // 2. Нагрузочная фаза с точным таймингом
        var latencies = new double[totalRequests];
        int errorCount = 0;
        int sqliteLockErrors = 0;
        int successCount = 0;

        int currentIndex = -1;

        var totalSw = Stopwatch.StartNew();

        await Parallel.ForEachAsync(
            requests,
            new ParallelOptions { MaxDegreeOfParallelism = concurrency },
            async (item, ct) =>
            {
                int idx = Interlocked.Increment(ref currentIndex);
                long startTimestamp = Stopwatch.GetTimestamp();

                try
                {
                    using var response = await client.GetAsync(item.Url, ct);
                    // Вычитываем тело, чтобы измерить полный цикл генерации Razor View и передачи байтов
                    _ = await response.Content.ReadAsByteArrayAsync(ct);

                    long endTimestamp = Stopwatch.GetTimestamp();
                    double latencyMs = (double)(endTimestamp - startTimestamp) * 1000.0 / Stopwatch.Frequency;
                    latencies[idx] = latencyMs;

                    if (response.StatusCode == item.ExpectedStatus)
                    {
                        Interlocked.Increment(ref successCount);
                    }
                    else
                    {
                        Interlocked.Increment(ref errorCount);
                    }
                }
                catch (Exception ex)
                {
                    long endTimestamp = Stopwatch.GetTimestamp();
                    double latencyMs = (double)(endTimestamp - startTimestamp) * 1000.0 / Stopwatch.Frequency;
                    latencies[idx] = latencyMs;

                    Interlocked.Increment(ref errorCount);

                    if (IsSqliteLockError(ex))
                    {
                        Interlocked.Increment(ref sqliteLockErrors);
                    }
                }
            });

        totalSw.Stop();

        // 3. Вычисление перцентилей и метрик
        Array.Sort(latencies);

        double totalSeconds = totalSw.Elapsed.TotalSeconds;
        double rps = totalRequests / totalSeconds;

        double min = latencies[0];
        double max = latencies[^1];
        double avg = latencies.Average();
        double p50 = latencies[(int)((totalRequests - 1) * 0.50)];
        double p95 = latencies[(int)((totalRequests - 1) * 0.95)];
        double p99 = latencies[(int)((totalRequests - 1) * 0.99)];
        double errorRate = ((double)errorCount / totalRequests) * 100.0;

        return new LoadBenchmarkResult
        {
            ScenarioName = scenarioName,
            TotalRequests = totalRequests,
            Concurrency = concurrency,
            DurationSeconds = totalSeconds,
            RPS = rps,
            LatencyMinMs = min,
            LatencyAvgMs = avg,
            LatencyP50Ms = p50,
            LatencyP95Ms = p95,
            LatencyP99Ms = p99,
            LatencyMaxMs = max,
            SuccessCount = successCount,
            ErrorCount = errorCount,
            ErrorRatePercent = errorRate,
            SqliteLockErrors = sqliteLockErrors
        };
    }

    private static bool IsSqliteLockError(Exception ex)
    {
        var current = ex;
        while (current is not null)
        {
            if (current is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 5 || sqlEx.Message.Contains("locked", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (current.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase))
                return true;

            current = current.InnerException;
        }

        return false;
    }
}
