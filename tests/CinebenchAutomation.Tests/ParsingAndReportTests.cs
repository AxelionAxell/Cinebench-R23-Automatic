using CinebenchAutomation.Core;
using CinebenchAutomation.Core.Models;
using CinebenchAutomation.Core.Services;

namespace CinebenchAutomation.Tests;

public class ScoreParserTests
{
    [Fact]
    public void Console_output_takes_last_plausible_cb_value()
    {
        string output = """
            Rendering (Pass 1)
            CB 15012.34 (0.00)
            Rendering (Pass 2)
            CB 15123.45 (0.00)
            """;
        Assert.Equal(15123.45, ScoreParser.ParseConsole(output, BenchmarkMode.MultiCore));
    }

    [Fact]
    public void Console_output_without_score_returns_null()
    {
        Assert.Null(ScoreParser.ParseConsole("Loading...\r\nDone", BenchmarkMode.MultiCore));
    }

    [Fact]
    public void Ocr_prefers_line_naming_the_test()
    {
        var lines = new[] { "CINEBENCH R23.200", "CPU (Multi Core) 15234 pts", "CPU (Single Core) 1890 pts", "MP Ratio 8.06 x" };
        var multi = ScoreParser.ParseOcr(lines, BenchmarkMode.MultiCore);
        var single = ScoreParser.ParseOcr(lines, BenchmarkMode.SingleCore);
        Assert.Equal(15234, multi!.Score);
        Assert.True(multi.Confident);
        Assert.Equal(1890, single!.Score);
        Assert.True(single.Confident);
    }

    [Fact]
    public void Ocr_handles_label_and_score_on_separate_lines()
    {
        var lines = new[] { "CPU (Multi Core)", "15234 pts" };
        var c = ScoreParser.ParseOcr(lines, BenchmarkMode.MultiCore);
        Assert.Equal(15234, c!.Score);
        Assert.True(c.Confident);
    }

    [Theory]
    [InlineData("15,234 pts", 15234)]
    [InlineData("15.234 pts", 15234)]
    [InlineData("15234pts", 15234)]
    public void Ocr_handles_thousands_separators(string line, double expected)
    {
        var c = ScoreParser.ParseOcr(new[] { "CPU (Multi Core) " + line }, BenchmarkMode.MultiCore);
        Assert.Equal(expected, c!.Score);
    }

    [Fact]
    public void Ocr_two_column_layout_is_rejoined_by_position()
    {
        // Windows OCR returns all labels, then all scores (column order). Positions put them back in rows.
        var lines = new ScoreParser.OcrLine[]
        {
            new("CPU (Multi Core)", 10, 100, 14),
            new("CPU (Single Core)", 10, 130, 14),
            new("15234 pts", 300, 101, 13),
            new("1890 pts", 300, 131, 13),
        };
        var multi = ScoreParser.ParseOcr(lines, BenchmarkMode.MultiCore);
        var single = ScoreParser.ParseOcr(lines, BenchmarkMode.SingleCore);
        Assert.Equal(15234, multi!.Score);
        Assert.True(multi.Confident);
        Assert.Equal(1890, single!.Score);
        Assert.True(single.Confident);
    }

    [Fact]
    public void Ocr_rejects_implausible_values()
    {
        Assert.Null(ScoreParser.ParseOcr(new[] { "CPU (Single Core) 99999 pts" }, BenchmarkMode.SingleCore));
    }

    [Fact]
    public void Ocr_unlabelled_score_is_low_confidence()
    {
        var c = ScoreParser.ParseOcr(new[] { "Results", "15234 pts" }, BenchmarkMode.MultiCore);
        Assert.NotNull(c);
        Assert.False(c!.Confident);
    }
}

public class StatisticsTests
{
    [Fact]
    public void Calculates_all_metrics()
    {
        var s = BenchmarkStatistics.Calculate([100, 102, 98, 104, 96]);
        Assert.Equal(5, s.Count);
        Assert.Equal(100, s.Average, 6);
        Assert.Equal(104, s.Highest);
        Assert.Equal(96, s.Lowest);
        Assert.Equal(8, s.Range);
        Assert.Equal(8, s.RangePercent, 6);
        Assert.Equal(Math.Sqrt(10), s.StandardDeviation, 6); // sample stddev: sum sq = 40, /4 = 10
        Assert.Equal(Math.Sqrt(10), s.CoefficientOfVariationPercent, 6);
    }

    [Fact]
    public void Only_completed_runs_with_scores_count()
    {
        var runs = new[]
        {
            new RunResult { Score = 100, Status = RunStatus.Completed },
            new RunResult { Score = 110, Status = RunStatus.ConfirmedManually },
            new RunResult { Score = 50, Status = RunStatus.Failed },
            new RunResult { Score = null, Status = RunStatus.Completed },
            new RunResult { Score = 1, Status = RunStatus.Skipped },
        };
        var s = BenchmarkStatistics.FromResults(runs);
        Assert.Equal(2, s.Count);
        Assert.Equal(105, s.Average);
    }

    [Fact]
    public void Empty_is_safe()
    {
        Assert.Equal(0, BenchmarkStatistics.Calculate([]).Count);
        Assert.Equal(0, BenchmarkStatistics.Calculate([123]).StandardDeviation);
    }
}

public class ResultManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cba-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void Device_folder_name_is_sanitized()
    {
        var rm = new ResultManager(_root, "Test:Rig/01 ");
        Assert.Equal(Path.Combine(_root, "Test_Rig_01"), rm.DeviceFolder);
    }

    [Fact]
    public void Screenshot_numbering_continues_and_never_overwrites()
    {
        var rm = new ResultManager(_root, "Rig");
        Assert.EndsWith("Run_01.png", rm.NextScreenshotPath());
        File.WriteAllText(Path.Combine(rm.DeviceFolder, "Run_01.png"), "x");
        File.WriteAllText(Path.Combine(rm.DeviceFolder, "Run_02.png"), "x");
        Assert.EndsWith("Run_03.png", rm.NextScreenshotPath());
        File.WriteAllText(Path.Combine(rm.DeviceFolder, "Run_99.png"), "x");
        Assert.EndsWith("Run_100.png", rm.NextScreenshotPath());
    }

    [Fact]
    public void Preferred_iteration_number_used_only_when_free()
    {
        var rm = new ResultManager(_root, "Rig");
        Assert.EndsWith("Run_07.png", rm.NextScreenshotPath(7));
        File.WriteAllText(Path.Combine(rm.DeviceFolder, "Run_07.png"), "x");
        Assert.EndsWith("Run_08.png", rm.NextScreenshotPath(7)); // taken → next after highest
    }

    [Fact]
    public void Follow_up_screenshots_use_their_own_series()
    {
        var rm = new ResultManager(_root, "Rig");
        for (int i = 1; i <= 10; i++) File.WriteAllText(Path.Combine(rm.DeviceFolder, $"Run_{i:00}.png"), "x");
        Assert.EndsWith("SingleCore_Run_01.png", rm.NextScreenshotPath(1, ResultManager.FollowUpPrefix));
        Assert.EndsWith("Run_11.png", rm.NextScreenshotPath(null));
        File.WriteAllText(Path.Combine(rm.DeviceFolder, "SingleCore_Run_01.png"), "x");
        Assert.EndsWith("SingleCore_Run_02.png", rm.NextScreenshotPath(1, ResultManager.FollowUpPrefix));
    }

    [Fact]
    public void Unfinished_follow_up_is_resumable_whichever_mode_is_selected()
    {
        var rm = new ResultManager(_root, "Rig");
        rm.SaveSessionState(new SessionState
        {
            SessionId = "S1-SC", Mode = BenchmarkMode.SingleCore, TotalIterations = 1, NextIteration = 1,
            IsFollowUp = true, ParentSessionId = "S1",
        });
        var multi = new AppSettings { OutputRoot = _root, DeviceName = "Rig", Mode = BenchmarkMode.MultiCore };
        var single = new AppSettings { OutputRoot = _root, DeviceName = "Rig", Mode = BenchmarkMode.SingleCore };
        Assert.Equal("S1-SC", BenchmarkController.FindResumableSession(multi)?.SessionId);
        Assert.Equal("S1-SC", BenchmarkController.FindResumableSession(single)?.SessionId);
    }

    [Fact]
    public void Unfinished_plain_session_only_resumes_for_its_own_mode()
    {
        var rm = new ResultManager(_root, "Rig");
        rm.SaveSessionState(new SessionState { SessionId = "S2", Mode = BenchmarkMode.MultiCore, TotalIterations = 10, NextIteration = 4 });
        Assert.NotNull(BenchmarkController.FindResumableSession(new AppSettings { OutputRoot = _root, DeviceName = "Rig", Mode = BenchmarkMode.MultiCore }));
        Assert.Null(BenchmarkController.FindResumableSession(new AppSettings { OutputRoot = _root, DeviceName = "Rig", Mode = BenchmarkMode.SingleCore }));
    }

    [Fact]
    public void Csv_round_trips_including_commas_and_quotes()
    {
        var rm = new ResultManager(_root, "Rig");
        rm.Add(new RunResult
        {
            SessionId = "S1", DeviceName = "Rig", Mode = BenchmarkMode.SingleCore, Iteration = 1, Score = 1888.5,
            ScoreSource = ScoreSource.Ocr, ScreenshotFile = "Run_01.png", Timestamp = new DateTime(2026, 12, 3, 10, 0, 0),
            Status = RunStatus.Completed, DurationSeconds = 612, Notes = "note, with \"quotes\"",
        });

        var reloaded = new ResultManager(_root, "Rig").AllResults.Single();
        Assert.Equal(1888.5, reloaded.Score);
        Assert.Equal(BenchmarkMode.SingleCore, reloaded.Mode);
        Assert.Equal(ScoreSource.Ocr, reloaded.ScoreSource);
        Assert.Equal("note, with \"quotes\"", reloaded.Notes);
        Assert.Equal(612, reloaded.DurationSeconds);
    }

    [Fact]
    public void Manual_correction_updates_source_and_persists()
    {
        var rm = new ResultManager(_root, "Rig");
        rm.Add(new RunResult { SessionId = "S1", Iteration = 3, Status = RunStatus.Completed, Timestamp = DateTime.Now });
        rm.UpdateScore("S1", 3, 15000);
        var r = new ResultManager(_root, "Rig").AllResults.Single();
        Assert.Equal(15000, r.Score);
        Assert.Equal(ScoreSource.Manual, r.ScoreSource);
    }

    [Fact]
    public void Session_state_round_trips()
    {
        var rm = new ResultManager(_root, "Rig");
        rm.SaveSessionState(new SessionState { SessionId = "S9", Mode = BenchmarkMode.MultiCore, TotalIterations = 10, NextIteration = 4 });
        var st = rm.LoadSessionState()!;
        Assert.Equal("S9", st.SessionId);
        Assert.Equal(3, st.CompletedIterations);
        Assert.False(st.IsFinished);
    }

    [Fact]
    public void Summary_csv_has_one_row_per_session()
    {
        var rm = new ResultManager(_root, "Rig");
        for (int i = 1; i <= 3; i++)
            rm.Add(new RunResult { SessionId = "A", DeviceName = "Rig", Iteration = i, Score = 100 + i, Status = RunStatus.Completed, Timestamp = DateTime.Now });
        rm.Add(new RunResult { SessionId = "B", DeviceName = "Rig", Iteration = 1, Score = 200, Status = RunStatus.Completed, Timestamp = DateTime.Now.AddHours(1) });
        new ReportGenerator().WriteSummaryCsv(rm);
        var lines = File.ReadAllLines(rm.SummaryCsvPath);
        Assert.Equal(3, lines.Length);
        Assert.StartsWith("A,Rig,MultiCore", lines[1]);
        Assert.Contains("102.00", lines[1]); // average of 101..103
    }
}

public class MiscTests
{
    [Fact]
    public void Command_line_uses_documented_flags_and_wrapper()
    {
        var multi = CommandLineRunner.BuildArguments(@"C:\CB\Cinebench.exe", BenchmarkMode.MultiCore, null);
        Assert.Equal("/c start \"parentconsole\" /b /wait \"C:\\CB\\Cinebench.exe\" g_CinebenchCpuXTest=true", multi);
        var single = CommandLineRunner.BuildArguments(@"C:\CB\Cinebench.exe", BenchmarkMode.SingleCore, 1);
        Assert.EndsWith("g_CinebenchCpu1Test=true g_CinebenchMinimumTestDuration=1", single);
    }

    [Fact]
    public void Settings_validation_catches_bad_values()
    {
        Assert.Null(new AppSettings { DeviceName = "x" }.Validate());
        Assert.NotNull(new AppSettings { DeviceName = "x", Iterations = 0 }.Validate());
        Assert.NotNull(new AppSettings { DeviceName = "x", SampleIntervalSeconds = 5, IdleConfirmSeconds = 6 }.Validate());
    }

    [Fact]
    public void Sanitize_file_name()
    {
        Assert.Equal("a_b", FileUtil.SanitizeFileName("a/b"));
        Assert.Equal("Device", FileUtil.SanitizeFileName(" .. "));
    }
}
