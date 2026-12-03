using System.Globalization;
using System.Text;
using CinebenchAutomation.Core.Models;

namespace CinebenchAutomation.Core.Services;

/// <summary>
/// Builds statistics and summary.csv (one row per session). Runs between iterations and at the end,
/// never while Cinebench is rendering.
/// </summary>
public sealed class ReportGenerator
{
    public static readonly string[] SummaryHeader =
    [
        "SessionId", "DeviceName", "Mode", "Started", "Finished", "RunsTotal", "RunsValid",
        "Average", "Highest", "Lowest", "Deviation", "DeviationPercent", "StdDev", "CoVPercent",
    ];

    public BenchmarkStatistics Calculate(IEnumerable<RunResult> results) => BenchmarkStatistics.FromResults(results);

    public void WriteSummaryCsv(ResultManager rm)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Csv.Line(SummaryHeader));
        var inv = CultureInfo.InvariantCulture;

        foreach (var g in rm.AllResults.GroupBy(r => r.SessionId).OrderBy(g => g.Min(r => r.Timestamp)))
        {
            var runs = g.ToList();
            var st = BenchmarkStatistics.FromResults(runs);
            var first = runs.MinBy(r => r.Timestamp)!;
            sb.AppendLine(Csv.Line(
            [
                g.Key,
                first.DeviceName,
                first.Mode.ShortName(),
                runs.Min(r => r.Timestamp).ToString("yyyy-MM-dd HH:mm:ss", inv),
                runs.Max(r => r.Timestamp).ToString("yyyy-MM-dd HH:mm:ss", inv),
                runs.Count.ToString(inv),
                st.Count.ToString(inv),
                st.Average.ToString("0.00", inv),
                st.Highest.ToString("0.##", inv),
                st.Lowest.ToString("0.##", inv),
                st.Range.ToString("0.##", inv),
                st.RangePercent.ToString("0.00", inv),
                st.StandardDeviation.ToString("0.00", inv),
                st.CoefficientOfVariationPercent.ToString("0.00", inv),
            ]));
        }
        FileUtil.WriteAllTextAtomic(rm.SummaryCsvPath, sb.ToString());
    }

    public static string FormatSummary(BenchmarkStatistics s, int totalRuns)
    {
        if (s.Count == 0) return $"Runs: {totalRuns}, no valid scores yet.";
        return string.Create(CultureInfo.InvariantCulture,
            $"Valid {s.Count}/{totalRuns} | Avg {s.Average:0.0} | High {s.Highest:0} | Low {s.Lowest:0} | " +
            $"Deviation {s.Range:0} ({s.RangePercent:0.00}%) | StdDev {s.StandardDeviation:0.0} (CoV {s.CoefficientOfVariationPercent:0.00}%)");
    }
}
