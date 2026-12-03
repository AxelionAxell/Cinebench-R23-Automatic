using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CinebenchAutomation.Core.Models;

namespace CinebenchAutomation.Core.Services;

/// <summary>
/// Owns the on-disk layout:
///   {OutputRoot}/{Device_Name}/Run_01.png … results.csv, summary.csv, session.log, session.json
/// Screenshots are numbered sequentially across sessions and never overwritten.
/// results.csv is rewritten atomically from memory after each change (it is small).
/// </summary>
public sealed partial class ResultManager
{
    public static readonly string[] CsvHeader =
    [
        "DeviceName", "Mode", "Iteration", "Score", "ScreenshotFile", "Timestamp", "Status",
        "ScoreSource", "DurationSeconds", "SessionId", "Notes",
    ];

    private readonly object _gate = new();
    private readonly List<RunResult> _all = new();

    public string DeviceFolder { get; }
    public string ResultsCsvPath => Path.Combine(DeviceFolder, "results.csv");
    public string SummaryCsvPath => Path.Combine(DeviceFolder, "summary.csv");
    public string SessionLogPath => Path.Combine(DeviceFolder, "session.log");
    public string SessionStatePath => Path.Combine(DeviceFolder, "session.json");

    public ResultManager(string outputRoot, string deviceName)
    {
        DeviceFolder = Path.Combine(outputRoot, FileUtil.SanitizeFileName(deviceName));
        Directory.CreateDirectory(DeviceFolder);
        Load();
    }

    public IReadOnlyList<RunResult> AllResults
    {
        get { lock (_gate) return _all.ToList(); }
    }

    public IReadOnlyList<RunResult> ResultsForSession(string sessionId)
    {
        lock (_gate) return _all.Where(r => r.SessionId == sessionId).OrderBy(r => r.Iteration).ToList();
    }

    public const string DefaultPrefix = "Run";
    public const string FollowUpPrefix = "SingleCore_Run";

    /// <summary>
    /// {prefix}_NN.png for the given iteration if that file does not exist yet (so a fresh folder gets Run_01…Run_10
    /// matching the iteration numbers); otherwise the next unused number after the highest existing one with that prefix.
    /// Never returns an existing file.
    /// </summary>
    public string NextScreenshotPath(int? preferredNumber = null, string prefix = DefaultPrefix)
    {
        if (preferredNumber is > 0)
        {
            string preferred = Path.Combine(DeviceFolder, $"{prefix}_{preferredNumber:00}.png");
            if (!File.Exists(preferred)) return preferred;
        }

        var rx = new Regex($@"^{Regex.Escape(prefix)}_(\d+)\.png$", RegexOptions.IgnoreCase);
        int max = 0;
        foreach (var f in Directory.EnumerateFiles(DeviceFolder, prefix + "_*.png"))
        {
            var m = rx.Match(Path.GetFileName(f));
            if (m.Success && int.TryParse(m.Groups[1].Value, out int n)) max = Math.Max(max, n);
        }
        int next = max + 1;
        string path;
        do { path = Path.Combine(DeviceFolder, $"{prefix}_{next:00}.png"); next++; } while (File.Exists(path));
        return path;
    }

    public void Add(RunResult r)
    {
        lock (_gate)
        {
            _all.RemoveAll(x => x.SessionId == r.SessionId && x.Iteration == r.Iteration);
            _all.Add(r);
            SaveCsvLocked();
        }
    }

    /// <summary>Manual score correction. Marks the score source as Manual.</summary>
    public void UpdateScore(string sessionId, int iteration, double? score, string? note = null)
    {
        lock (_gate)
        {
            var r = _all.FirstOrDefault(x => x.SessionId == sessionId && x.Iteration == iteration)
                    ?? throw new KeyNotFoundException($"Run {iteration} of session {sessionId} not found.");
            r.Score = score;
            r.ScoreSource = score is null ? ScoreSource.None : ScoreSource.Manual;
            if (!string.IsNullOrWhiteSpace(note)) r.Notes = string.IsNullOrEmpty(r.Notes) ? note : $"{r.Notes}; {note}";
            SaveCsvLocked();
        }
    }

    public void Save()
    {
        lock (_gate) SaveCsvLocked();
    }

    private void SaveCsvLocked()
    {
        var sb = new StringBuilder();
        sb.AppendLine(Csv.Line(CsvHeader));
        foreach (var r in _all.OrderBy(x => x.Timestamp).ThenBy(x => x.Iteration))
            sb.AppendLine(ToCsv(r));
        FileUtil.WriteAllTextAtomic(ResultsCsvPath, sb.ToString());
    }

    internal static string ToCsv(RunResult r) => Csv.Line(
    [
        r.DeviceName,
        r.Mode.ShortName(),
        r.Iteration.ToString(CultureInfo.InvariantCulture),
        r.Score?.ToString("0.##", CultureInfo.InvariantCulture) ?? "",
        r.ScreenshotFile,
        r.Timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        r.Status.ToString(),
        r.ScoreSource.ToString(),
        r.DurationSeconds.ToString("0", CultureInfo.InvariantCulture),
        r.SessionId,
        r.Notes,
    ]);

    private void Load()
    {
        if (!File.Exists(ResultsCsvPath)) return;
        var rows = Csv.Parse(File.ReadAllText(ResultsCsvPath));
        if (rows.Count == 0) return;
        var header = rows[0];
        int Col(string name) => header.FindIndex(h => h.Equals(name, StringComparison.OrdinalIgnoreCase));
        int cDev = Col("DeviceName"), cMode = Col("Mode"), cIt = Col("Iteration"), cScore = Col("Score"),
            cShot = Col("ScreenshotFile"), cTs = Col("Timestamp"), cStatus = Col("Status"), cSrc = Col("ScoreSource"),
            cDur = Col("DurationSeconds"), cSess = Col("SessionId"), cNotes = Col("Notes");

        string Get(List<string> row, int i) => i >= 0 && i < row.Count ? row[i] : "";

        foreach (var row in rows.Skip(1))
        {
            if (row.Count < 3) continue;
            var r = new RunResult
            {
                DeviceName = Get(row, cDev),
                Mode = Get(row, cMode).StartsWith("Single", StringComparison.OrdinalIgnoreCase) ? BenchmarkMode.SingleCore : BenchmarkMode.MultiCore,
                Iteration = int.TryParse(Get(row, cIt), out var it) ? it : 0,
                Score = double.TryParse(Get(row, cScore), NumberStyles.Float, CultureInfo.InvariantCulture, out var sc) ? sc : null,
                ScreenshotFile = Get(row, cShot),
                Timestamp = DateTime.TryParse(Get(row, cTs), CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts) ? ts : DateTime.MinValue,
                Status = Enum.TryParse<RunStatus>(Get(row, cStatus), out var st) ? st : RunStatus.Failed,
                ScoreSource = Enum.TryParse<ScoreSource>(Get(row, cSrc), out var src) ? src : ScoreSource.None,
                DurationSeconds = double.TryParse(Get(row, cDur), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0,
                SessionId = Get(row, cSess),
                Notes = Get(row, cNotes),
            };
            _all.Add(r);
        }
    }

    // ---- Session checkpoint ---------------------------------------------------------------

    public SessionState? LoadSessionState()
    {
        try
        {
            if (!File.Exists(SessionStatePath)) return null;
            return JsonSerializer.Deserialize<SessionState>(File.ReadAllText(SessionStatePath), AppSettings.JsonOptions);
        }
        catch (Exception)
        {
            return null;
        }
    }

    public void SaveSessionState(SessionState state)
    {
        state.UpdatedUtc = DateTime.UtcNow;
        FileUtil.WriteAllTextAtomic(SessionStatePath, JsonSerializer.Serialize(state, AppSettings.JsonOptions));
    }
}
