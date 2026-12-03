namespace CinebenchAutomation.Core.Models;

public sealed record BenchmarkStatistics(
    int Count,
    double Average,
    double Highest,
    double Lowest,
    /// <summary>Score deviation: highest − lowest.</summary>
    double Range,
    /// <summary>Score deviation as a percentage of the average.</summary>
    double RangePercent,
    /// <summary>Sample standard deviation (n − 1).</summary>
    double StandardDeviation,
    /// <summary>Coefficient of variation in percent (stddev / average).</summary>
    double CoefficientOfVariationPercent)
{
    public static readonly BenchmarkStatistics Empty = new(0, 0, 0, 0, 0, 0, 0, 0);

    public static BenchmarkStatistics Calculate(IEnumerable<double> scores)
    {
        var s = scores.ToArray();
        if (s.Length == 0) return Empty;

        double avg = s.Average();
        double max = s.Max();
        double min = s.Min();
        double range = max - min;
        double sd = s.Length > 1
            ? Math.Sqrt(s.Sum(x => (x - avg) * (x - avg)) / (s.Length - 1))
            : 0;

        return new BenchmarkStatistics(
            s.Length, avg, max, min, range,
            avg == 0 ? 0 : range / avg * 100,
            sd,
            avg == 0 ? 0 : sd / avg * 100);
    }

    public static BenchmarkStatistics FromResults(IEnumerable<RunResult> results) =>
        Calculate(results.Where(r => r.IsValidForStats).Select(r => r.Score!.Value));
}
