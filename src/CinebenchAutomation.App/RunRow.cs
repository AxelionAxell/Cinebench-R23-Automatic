using System.Globalization;
using CinebenchAutomation.Core.Models;

namespace CinebenchAutomation.App;

/// <summary>Grid row for one run. Score is editable text; edits go back through the controller.</summary>
public sealed class RunRow : ObservableObject
{
    private readonly Action<RunRow, double?> _onScoreEdited;
    private string _scoreText;

    public RunRow(RunResult r, Action<RunRow, double?> onScoreEdited)
    {
        Result = r;
        _onScoreEdited = onScoreEdited;
        _scoreText = r.Score?.ToString("0.##", CultureInfo.InvariantCulture) ?? "";
    }

    public RunResult Result { get; }
    public int Iteration => Result.Iteration;
    public string Test => Result.Mode == BenchmarkMode.MultiCore ? "Multi" : "Single";
    public string Status => Result.Status switch
    {
        RunStatus.ConfirmedManually => "Confirmed",
        _ => Result.Status.ToString(),
    };

    public string StatusLevel => Result.Status switch
    {
        RunStatus.Completed or RunStatus.ConfirmedManually => "ok",
        RunStatus.Skipped => "warn",
        _ => "bad",
    };

    public string Tooltip => string.Join("\n", new[]
    {
        Result.ScreenshotFile,
        Result.ScoreSource == ScoreSource.None ? "" : $"Score source: {Result.ScoreSource}",
        Result.Notes,
    }.Where(s => !string.IsNullOrEmpty(s)));
    public string Source => Result.ScoreSource == ScoreSource.None ? "" : Result.ScoreSource.ToString();
    public string Screenshot => Result.ScreenshotFile;
    public string Time => Result.Timestamp.ToString("HH:mm:ss");
    public string Duration => Result.DurationSeconds > 0 ? TimeSpan.FromSeconds(Result.DurationSeconds).ToString(@"m\:ss") : "";
    public string Notes => Result.Notes;

    public string ScoreText
    {
        get => _scoreText;
        set
        {
            string t = (value ?? "").Trim();
            if (t.Length == 0)
            {
                if (Set(ref _scoreText, "")) _onScoreEdited(this, null);
                return;
            }
            if (double.TryParse(t.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0)
            {
                if (Set(ref _scoreText, v.ToString("0.##", CultureInfo.InvariantCulture))) _onScoreEdited(this, v);
            }
            else
            {
                OnPropertyChanged(); // reject: revert the cell to the last valid value
            }
        }
    }
}
