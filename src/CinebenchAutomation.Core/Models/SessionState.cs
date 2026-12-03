namespace CinebenchAutomation.Core.Models;

/// <summary>
/// Recovery checkpoint written to session.json after every iteration (atomic replace).
/// If the tool or PC dies mid-session, the next start offers to resume at <see cref="NextIteration"/>.
/// </summary>
public sealed class SessionState
{
    public string SessionId { get; set; } = "";
    public string DeviceName { get; set; } = "";
    public BenchmarkMode Mode { get; set; }
    public LaunchMode LaunchMode { get; set; }
    public int TotalIterations { get; set; }
    public int NextIteration { get; set; } = 1;
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public bool IsFinished { get; set; }

    /// <summary>Single Core runs to start automatically when this (Multi Core) session completes. Snapshot of the setting at session start.</summary>
    public int FollowUpSingleCoreRuns { get; set; }

    /// <summary>True for the automatic Single Core session that follows a Multi Core session.</summary>
    public bool IsFollowUp { get; set; }

    /// <summary>For a follow-up: the Multi Core session it belongs to.</summary>
    public string? ParentSessionId { get; set; }

    public int CompletedIterations => NextIteration - 1;
}
