using System.Globalization;
using System.Text.RegularExpressions;
using CinebenchAutomation.Core.Models;

namespace CinebenchAutomation.Core.Services;

public sealed record ScoreCandidate(double Score, string SourceLine, bool Confident);

/// <summary>Pure text parsing for Cinebench scores (console output and OCR text). Unit-tested.</summary>
public static partial class ScoreParser
{
    // Plausible R23 ranges (with headroom). Values outside are rejected as OCR/parse errors.
    public static (double Min, double Max) PlausibleRange(BenchmarkMode mode) =>
        mode == BenchmarkMode.MultiCore ? (100, 250_000) : (50, 10_000);

    public static bool IsPlausible(double score, BenchmarkMode mode)
    {
        var (min, max) = PlausibleRange(mode);
        return score >= min && score <= max;
    }

    // Console: R23 prints e.g. "CB 15234.56 (0.00)". Take the last occurrence (final result).
    [GeneratedRegex(@"\bCB\s+(\d{2,6}(?:[.,]\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex ConsoleScoreRegex();

    public static double? ParseConsole(string output, BenchmarkMode mode)
    {
        double? last = null;
        foreach (Match m in ConsoleScoreRegex().Matches(output))
        {
            if (TryNumber(m.Groups[1].Value, out var v) && IsPlausible(v, mode)) last = v;
        }
        return last;
    }

    // OCR: GUI shows "CPU (Multi Core)  15234 pts". OCR may split, drop spaces, or read thousands separators.
    [GeneratedRegex(@"(\d{1,3}(?:[ ,.]\d{3})+|\d{2,6})\s*pts\b", RegexOptions.IgnoreCase)]
    private static partial Regex PtsRegex();

    /// <summary>
    /// Find the score for <paramref name="mode"/> in OCR lines. A number followed by "pts" on the line that names the
    /// test is a confident match. A lone "pts" number elsewhere is a non-confident fallback.
    /// </summary>
    public static ScoreCandidate? ParseOcr(IReadOnlyList<string> lines, BenchmarkMode mode)
    {
        string key = mode == BenchmarkMode.MultiCore ? "multi" : "single";
        string otherKey = mode == BenchmarkMode.MultiCore ? "single" : "multi";

        ScoreCandidate? fallback = null;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];
            foreach (Match m in PtsRegex().Matches(line))
            {
                if (!TryNumber(m.Groups[1].Value, out var v) || !IsPlausible(v, mode)) continue;

                string norm = Normalize(line);
                string prev = i > 0 ? Normalize(lines[i - 1]) : "";
                if (norm.Contains(key) || (!norm.Contains(otherKey) && prev.Contains(key) && !prev.Contains("pts")))
                    return new ScoreCandidate(v, line, Confident: true);

                if (!norm.Contains(otherKey) && fallback is null)
                    fallback = new ScoreCandidate(v, line, Confident: false);
            }
        }
        return fallback;
    }

    /// <summary>One OCR line with its bounding box (pixels).</summary>
    public readonly record struct OcrLine(string Text, double X, double Y, double Height);

    /// <summary>
    /// OCR engines read two-column layouts ("CPU (Multi Core)" …… "15234 pts") as separate lines.
    /// Re-join lines whose vertical centres line up into visual rows (left to right), then parse.
    /// </summary>
    public static ScoreCandidate? ParseOcr(IReadOnlyList<OcrLine> lines, BenchmarkMode mode) =>
        ParseOcr(GroupIntoRows(lines), mode);

    public static List<string> GroupIntoRows(IReadOnlyList<OcrLine> lines)
    {
        var rows = new List<List<OcrLine>>();
        foreach (var l in lines.OrderBy(l => l.Y + l.Height / 2))
        {
            double c = l.Y + l.Height / 2;
            var row = rows.LastOrDefault();
            if (row is not null)
            {
                var r0 = row[0];
                double rc = r0.Y + r0.Height / 2;
                if (Math.Abs(c - rc) <= Math.Max(l.Height, r0.Height) * 0.5)
                {
                    row.Add(l);
                    continue;
                }
            }
            rows.Add(new List<OcrLine> { l });
        }
        return rows.Select(r => string.Join("  ", r.OrderBy(x => x.X).Select(x => x.Text))).ToList();
    }

    private static string Normalize(string s) => s.ToLowerInvariant().Replace(" ", "");

    internal static bool TryNumber(string raw, out double value)
    {
        raw = raw.Trim();
        // "15,234" / "15.234" / "15 234" are thousands groupings (R23 shows whole points in the GUI).
        if (Regex.IsMatch(raw, @"^\d{1,3}([ ,.]\d{3})+$"))
            raw = Regex.Replace(raw, @"[ ,.]", "");
        else
            raw = raw.Replace(',', '.');
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}
