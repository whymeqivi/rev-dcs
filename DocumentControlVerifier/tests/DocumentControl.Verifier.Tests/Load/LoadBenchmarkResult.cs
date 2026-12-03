using System.Globalization;
using System.Text;

namespace DocumentControl.Verifier.Tests.Load;

/// <summary>
/// Метрики результатов нагрузочного тестирования сценария.
/// </summary>
public sealed class LoadBenchmarkResult
{
    public required string ScenarioName { get; init; }
    public required int TotalRequests { get; init; }
    public required int Concurrency { get; init; }
    public required double DurationSeconds { get; init; }
    public required double RPS { get; init; }
    public required double LatencyMinMs { get; init; }
    public required double LatencyAvgMs { get; init; }
    public required double LatencyP50Ms { get; init; }
    public required double LatencyP95Ms { get; init; }
    public required double LatencyP99Ms { get; init; }
    public required double LatencyMaxMs { get; init; }
    public required int SuccessCount { get; init; }
    public required int ErrorCount { get; init; }
    public required double ErrorRatePercent { get; init; }
    public required int SqliteLockErrors { get; init; }

    public string ToMarkdownRow()
    {
        return string.Format(
            CultureInfo.InvariantCulture,
            "| {0,-41} | {1,7} | {2,4} | {3,9:F1} | {4,7:F2} | {5,7:F2} | {6,7:F2} | {7,7:F2} | {8,7:F2} | {9,7:F2} | {10,6:F2}% | {11,4} |",
            ScenarioName, TotalRequests, Concurrency, RPS, LatencyMinMs, LatencyAvgMs, LatencyP50Ms, LatencyP95Ms, LatencyP99Ms, LatencyMaxMs, ErrorRatePercent, SqliteLockErrors);
    }

    public static string MarkdownHeader()
    {
        var sb = new StringBuilder();
        sb.AppendLine("| Scenario                                  | Requests| Conc |       RPS | Min(ms) | Avg(ms) | P50(ms) | P95(ms) | P99(ms) | Max(ms) |  Error% | Lock |");
        sb.AppendLine("|:------------------------------------------|--------:|-----:|----------:|--------:|--------:|--------:|--------:|--------:|--------:|--------:|-----:|");
        return sb.ToString().TrimEnd();
    }
}
