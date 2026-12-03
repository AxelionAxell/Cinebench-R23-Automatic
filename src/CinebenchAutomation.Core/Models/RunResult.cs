namespace CinebenchAutomation.Core.Models;

/// <summary>One benchmark iteration. Mutable so a score can be corrected manually after the fact.</summary>
public sealed class RunResult
{
    public string SessionId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public BenchmarkMode Mode { get; set; }
    public int Iteration { get; set; }
    public double? Score { get; set; }
    public ScoreSource ScoreSource { get; set; }
    public string ScreenshotFile { get; set; } = "";
    public DateTime Timestamp { get; set; }
    public RunStatus Status { get; set; }
    public double DurationSeconds { get; set; }
    public string Notes { get; set; } = "";

    /// <summary>True when the run counts toward statistics.</summary>
    public bool IsValidForStats =>
        Score is > 0 && Status is RunStatus.Completed or RunStatus.ConfirmedManually;
}
