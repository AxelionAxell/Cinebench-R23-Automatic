using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using CinebenchAutomation.Core;
using CinebenchAutomation.Core.Models;
using CinebenchAutomation.Core.Services;
using Microsoft.Win32;

namespace CinebenchAutomation.App;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly Dispatcher _ui = Application.Current.Dispatcher;
    private readonly LoggingService _log = new();
    private readonly BenchmarkController _controller;

    private ControllerState _state = ControllerState.Idle;
    private string _status = "Ready.";
    private string _cinebenchStatus = "Checking…";
    private int _currentIteration;
    private int _totalIterations;     // of the session currently running (Multi, or the Single follow-up)
    private int _overallTotal;        // Multi runs + follow-up Single runs
    private string _currentTest = "";
    private string _phase = "";
    private string _elapsed = "";
    private string _cpuLoad = "";
    private string _latestResult = "";
    private string _summary = "No results yet.";
    private ConfirmationRequest? _pendingConfirmation;
    private string _ocrAvailability = "";
    private string _calibrationMessage = "";
    private DispatcherTimer? _calibrationTimer;

    public MainViewModel()
    {
        Settings = AppSettings.Load();
        _controller = new BenchmarkController(_log);

        _log.EntryLogged += e => _ui.BeginInvoke(() =>
        {
            LogLines.Add(e.ToString());
            while (LogLines.Count > 500) LogLines.RemoveAt(0);
        });
        _controller.StateChanged += s => _ui.BeginInvoke(() => State = s);
        _controller.StatusChanged += m => _ui.BeginInvoke(() => Status = m);
        _controller.ProgressChanged += p => _ui.BeginInvoke(() => ApplyProgress(p));
        _controller.RunRecorded += r => _ui.BeginInvoke(() => OnRunRecorded(r));
        _controller.StatisticsUpdated += _ => _ui.BeginInvoke(RecomputeSummary);
        _controller.ConfirmationRequired += c => _ui.BeginInvoke(() => PendingConfirmation = c);

        StartCommand = new RelayCommand(Start, () => IsIdle);
        PauseCommand = new RelayCommand(_controller.RequestPause,
            () => State is ControllerState.Running or ControllerState.Preparing);
        ResumeCommand = new RelayCommand(_controller.Resume,
            () => State is ControllerState.Paused or ControllerState.PausePending);
        StopCommand = new RelayCommand(StopSession, () => !IsIdle && State != ControllerState.Stopping);

        BrowseCinebenchCommand = new RelayCommand(BrowseCinebench, () => IsIdle);
        DetectCommand = new RelayCommand(Detect, () => IsIdle);
        BrowseOutputCommand = new RelayCommand(BrowseOutput, () => IsIdle);
        OpenOutputCommand = new RelayCommand(OpenOutput);
        CalibrateMultiCommand = new RelayCommand(() => Calibrate(BenchmarkMode.MultiCore), () => IsIdle && _calibrationTimer is null);
        CalibrateSingleCommand = new RelayCommand(() => Calibrate(BenchmarkMode.SingleCore), () => IsIdle && _calibrationTimer is null);
        InspectUiaCommand = new RelayCommand(InspectUia, () => IsIdle);
        ReloadResultsCommand = new RelayCommand(LoadExistingResults, () => IsIdle);

        ConfirmCompletedCommand = new RelayCommand(() => Decide(ManualDecision.AcceptAsCompleted),
            () => PendingConfirmation?.CanAcceptAsCompleted == true);
        ConfirmRetryCommand = new RelayCommand(() => Decide(ManualDecision.Retry), () => PendingConfirmation is not null);
        ConfirmSkipCommand = new RelayCommand(() => Decide(ManualDecision.Skip), () => PendingConfirmation is not null);
        ConfirmStopCommand = new RelayCommand(() => Decide(ManualDecision.StopSession), () => PendingConfirmation is not null);

        _log.Info($"Cinebench Automation started. {Environment.ProcessorCount} logical CPUs, {Environment.OSVersion}.");
        LoadExistingResults();
        Detect();
    }

    // ------------------------------------------------------------------ bindables ----

    public AppSettings Settings { get; }

    public static IReadOnlyList<BenchmarkMode> Modes { get; } = Enum.GetValues<BenchmarkMode>();
    public static IReadOnlyList<LaunchMode> LaunchModes { get; } = Enum.GetValues<LaunchMode>();
    public static IReadOnlyList<ScreenshotMethod> ScreenshotMethods { get; } = Enum.GetValues<ScreenshotMethod>();
    public static IReadOnlyList<ClickMethod> ClickMethods { get; } = Enum.GetValues<ClickMethod>();

    public ObservableCollection<RunRow> Runs { get; } = new();
    public ObservableCollection<string> LogLines { get; } = new();

    public ControllerState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            OnPropertyChanged(nameof(IsIdle));
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(StateLevel));
            OnPropertyChanged(nameof(ShowPause));
            OnPropertyChanged(nameof(ShowResume));
            if (value is ControllerState.Idle or ControllerState.Finished or ControllerState.Faulted)
                PendingConfirmation = null;
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public bool IsIdle => State is ControllerState.Idle or ControllerState.Finished or ControllerState.Faulted;

    public string StateText => State switch
    {
        ControllerState.Idle => "Ready",
        ControllerState.PausePending => "Pausing",
        ControllerState.WaitingForConfirmation => "Needs you",
        _ => State.ToString(),
    };

    /// <summary>Colour key for the status dot.</summary>
    public string StateLevel => State switch
    {
        ControllerState.Running or ControllerState.Preparing => "accent",
        ControllerState.Finished => "ok",
        ControllerState.Paused or ControllerState.PausePending or ControllerState.WaitingForConfirmation or ControllerState.Stopping => "warn",
        ControllerState.Faulted => "bad",
        _ => "idle",
    };

    public bool ShowPause => State is ControllerState.Running or ControllerState.Preparing;
    public bool ShowResume => State is ControllerState.Paused or ControllerState.PausePending;

    public string Status { get => _status; private set => Set(ref _status, value); }
    public string CinebenchStatus { get => _cinebenchStatus; private set => Set(ref _cinebenchStatus, value); }

    private string _cinebenchLevel = "idle";
    private string _cinebenchDetail = "";
    public string CinebenchLevel { get => _cinebenchLevel; private set => Set(ref _cinebenchLevel, value); }
    public string CinebenchDetail { get => _cinebenchDetail; private set => Set(ref _cinebenchDetail, value); }

    // ---- stat tiles (per test; Multi and Single are never mixed) ----
    private BenchmarkStatistics _multi = BenchmarkStatistics.Empty, _single = BenchmarkStatistics.Empty;
    private static string N(double v) => v.ToString("#,0", CultureInfo.InvariantCulture);
    public string MultiAvgText => _multi.Count == 0 ? "–" : N(_multi.Average);
    public string MultiAvgSub => _multi.Count == 0 ? "Multi Core avg" : $"Multi Core avg · n={_multi.Count}";
    public string StdDevText => _multi.Count < 2 ? "–" : _multi.StandardDeviation.ToString("0.0", CultureInfo.InvariantCulture);
    public string StdDevSub => _multi.Count < 2 ? "Std dev" : $"Std dev · CoV {_multi.CoefficientOfVariationPercent:0.00}%";
    public string RangeText => _multi.Count < 2 ? "–" : N(_multi.Range);
    public string RangeSub => _multi.Count < 2 ? "Deviation" : $"Deviation · {_multi.RangePercent:0.00}%";
    public string RangeTip => _multi.Count < 2 ? "Highest − lowest Multi Core score" : $"Low {N(_multi.Lowest)} · High {N(_multi.Highest)}";
    public string SingleText => _single.Count == 0 ? "–" : N(_single.Average);
    public string SingleSub => _single.Count <= 1 ? "Single Core" : $"Single Core avg · n={_single.Count}";
    public string Phase { get => _phase; private set => Set(ref _phase, value); }
    public string Elapsed { get => _elapsed; private set => Set(ref _elapsed, value); }
    public string CpuLoad { get => _cpuLoad; private set => Set(ref _cpuLoad, value); }
    public string LatestResult { get => _latestResult; private set => Set(ref _latestResult, value); }
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public string OcrAvailability { get => _ocrAvailability; private set => Set(ref _ocrAvailability, value); }
    public string CalibrationMessage { get => _calibrationMessage; private set => Set(ref _calibrationMessage, value); }

    public string IterationText => _totalIterations == 0 ? "0" : $"{_currentIteration}";
    public string IterationTotalText => _totalIterations == 0 ? $"/ {Settings.Iterations}" : $"/ {_totalIterations}";
    public string CurrentTest => string.IsNullOrEmpty(_currentTest) ? "Not started" : _currentTest;

    /// <summary>Runs processed so far in this session group (Multi + follow-up), excluding aborted ones that will be redone.</summary>
    private int OverallDone => Runs.Count(r => r.Result.Status != RunStatus.Aborted);
    public double OverallProgress => _overallTotal == 0 ? 0 : Math.Min(100, 100.0 * OverallDone / _overallTotal);
    public string OverallProgressText => _overallTotal == 0 ? "" : $"{Math.Min(OverallDone, _overallTotal)}/{_overallTotal}";

    /// <summary>When Multi Core is selected: Single Core runs that follow automatically.</summary>
    public bool FollowUpApplies => Settings.Mode == BenchmarkMode.MultiCore && Settings.FollowUpSingleCoreRuns > 0;

    /// <summary>Statistics per test: Multi and Single scores must never be averaged together.</summary>
    private void RecomputeSummary()
    {
        _multi = BenchmarkStatistics.FromResults(Runs.Where(r => r.Result.Mode == BenchmarkMode.MultiCore).Select(r => r.Result));
        _single = BenchmarkStatistics.FromResults(Runs.Where(r => r.Result.Mode == BenchmarkMode.SingleCore).Select(r => r.Result));
        foreach (var p in new[] { nameof(MultiAvgText), nameof(MultiAvgSub), nameof(StdDevText), nameof(StdDevSub),
                     nameof(RangeText), nameof(RangeSub), nameof(RangeTip), nameof(SingleText), nameof(SingleSub), nameof(HasRuns) })
            OnPropertyChanged(p);

        if (Runs.Count == 0) { Summary = "No results yet."; return; }
        Summary = string.Join(Environment.NewLine, Runs
            .GroupBy(r => r.Result.Mode)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Key.DisplayName()}: " +
                         ReportGenerator.FormatSummary(BenchmarkStatistics.FromResults(g.Select(x => x.Result)), g.Count())));
    }

    public ConfirmationRequest? PendingConfirmation
    {
        get => _pendingConfirmation;
        private set
        {
            Set(ref _pendingConfirmation, value);
            OnPropertyChanged(nameof(HasPendingConfirmation));
            CommandManager.InvalidateRequerySuggested();
            if (value is not null) SystemSounds();
        }
    }

    public bool HasPendingConfirmation => PendingConfirmation is not null;
    public bool HasRuns => Runs.Count > 0;

    public string MultiPointText => Settings.MultiCoreStartPoint is { } p ? $"{p.X}, {p.Y}" : "Not set";
    public string SinglePointText => Settings.SingleCoreStartPoint is { } p ? $"{p.X}, {p.Y}" : "Not set";
    public string MultiPointLevel => Settings.MultiCoreStartPoint is null ? "idle" : "ok";
    public string SinglePointLevel => Settings.SingleCoreStartPoint is null ? "idle" : "ok";

    public int? CliMinDuration
    {
        get => Settings.CommandLineMinimumDurationSeconds;
        set => Settings.CommandLineMinimumDurationSeconds = value is > 0 ? value : null;
    }

    // ------------------------------------------------------------------ commands -----

    public ICommand StartCommand { get; }
    public ICommand PauseCommand { get; }
    public ICommand ResumeCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand BrowseCinebenchCommand { get; }
    public ICommand DetectCommand { get; }
    public ICommand BrowseOutputCommand { get; }
    public ICommand OpenOutputCommand { get; }
    public ICommand CalibrateMultiCommand { get; }
    public ICommand CalibrateSingleCommand { get; }
    public ICommand InspectUiaCommand { get; }
    public ICommand ReloadResultsCommand { get; }
    public ICommand ConfirmCompletedCommand { get; }
    public ICommand ConfirmRetryCommand { get; }
    public ICommand ConfirmSkipCommand { get; }
    public ICommand ConfirmStopCommand { get; }

    private void Start()
    {
        if (Settings.Validate() is { } err)
        {
            MessageBox.Show(err, "Invalid settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (Settings.LaunchMode == LaunchMode.Gui)
        {
            var pt = Settings.Mode == BenchmarkMode.MultiCore ? Settings.MultiCoreStartPoint : Settings.SingleCoreStartPoint;
            if (pt is null && !Settings.PreferUiAutomation)
            {
                MessageBox.Show("Calibrate the Start button position for this test first (Calibration section).",
                    "Calibration needed", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (FollowUpApplies && Settings.SingleCoreStartPoint is null)
            {
                var ans = MessageBox.Show(
                    "The automatic Single Core run needs the Single Core Start button. It is not calibrated, so unless " +
                    "UI Automation works for your Cinebench build, the tool will stop and ask you before that run.\n\n" +
                    "OK: continue anyway. Cancel: calibrate first.",
                    "Single Core not calibrated", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
                if (ans != MessageBoxResult.OK) return;
            }
        }

        if (Settings.LaunchMode == LaunchMode.CommandLine)
        {
            var go = MessageBox.Show(
                "Command-line mode: Cinebench quits when each test ends, so no screenshot of the score is possible. " +
                "The score is read from Cinebench's console output and its log is saved per run.\n\nContinue?",
                "Command-line mode", MessageBoxButton.OKCancel, MessageBoxImage.Information);
            if (go != MessageBoxResult.OK) return;
        }

        SessionState? resume = null;
        try
        {
            var pending = BenchmarkController.FindResumableSession(Settings);
            if (pending is not null)
            {
                var answer = MessageBox.Show(
                    $"An unfinished {pending.Mode.DisplayName()} session ({pending.SessionId}) for this device stopped after " +
                    $"{pending.CompletedIterations} of {pending.TotalIterations} runs.\n\nYes: resume it at run {pending.NextIteration}.\n" +
                    "No: start a new session (previous results and screenshots are kept).",
                    "Resume session?", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Cancel) return;
                if (answer == MessageBoxResult.Yes) resume = pending;
            }
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not read previous session state: {ex.Message}");
        }

        SaveSettings();
        Runs.Clear();
        if (resume is not null)
        {
            foreach (var r in _controller.OpenExisting(Settings)) Runs.Add(new RunRow(r, OnScoreEdited));
        }
        _totalIterations = resume?.TotalIterations ?? Settings.Iterations;
        _currentIteration = resume?.NextIteration ?? 1;
        _overallTotal = resume switch
        {
            null => Settings.Iterations + (FollowUpApplies ? Settings.FollowUpSingleCoreRuns : 0),
            { IsFollowUp: true } => Runs.Count(r => r.Result.SessionId == resume.ParentSessionId) + resume.TotalIterations,
            _ => resume.TotalIterations + resume.FollowUpSingleCoreRuns,
        };
        _currentTest = resume is { IsFollowUp: true } ? "Single Core (automatic follow-up)"
            : (resume?.Mode ?? Settings.Mode).DisplayName();
        OnPropertyChanged(nameof(CurrentTest));
        RecomputeSummary();
        RaiseProgress();
        LatestResult = "";

        var snapshot = CloneSettings(Settings);
        _ = Task.Run(() => _controller.RunSessionAsync(snapshot, resume));
    }

    private void StopSession()
    {
        if (MessageBox.Show("Stop the session after recording the current state? A run in progress is marked Aborted; " +
                            "Cinebench itself is not stopped.", "Stop session",
                MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            _controller.Stop();
    }

    private void Decide(ManualDecision d)
    {
        PendingConfirmation = null;
        _controller.Confirm(d);
    }

    private void BrowseCinebench()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Cinebench.exe (R23)",
            Filter = "Cinebench|Cinebench*.exe|Executables|*.exe",
            FileName = Settings.CinebenchPath,
        };
        if (dlg.ShowDialog() == true)
        {
            Settings.CinebenchPath = dlg.FileName;
            RefreshSettings();
            Detect();
        }
    }

    private async void Detect()
    {
        CinebenchStatus = "Checking…";
        var path = Settings.CinebenchPath;
        try
        {
            var (installs, running) = await Task.Run(() =>
                (_controller.Detector.FindInstallations(path), _controller.Detector.FindRunning()));

            if (string.IsNullOrWhiteSpace(Settings.CinebenchPath) || !File.Exists(Settings.CinebenchPath))
            {
                var best = installs.FirstOrDefault(i => i.LooksLikeR23) ?? installs.FirstOrDefault();
                if (best is not null)
                {
                    Settings.CinebenchPath = best.ExePath;
                    RefreshSettings();
                }
            }

            var current = installs.FirstOrDefault(i => string.Equals(i.ExePath, Settings.CinebenchPath, StringComparison.OrdinalIgnoreCase));
            string inst = current is null
                ? "Cinebench.exe not found. Browse to it, or start Cinebench (GUI mode can use a running instance)."
                : $"Installed: v{current.Version}{(current.LooksLikeR23 ? "" : " (warning: this does not look like R23)")}";
            string run = running.Count == 0
                ? "Not running."
                : $"Running: PID {running[0].Process.Id} \"{running[0].WindowTitle}\"{(running.Count > 1 ? $" (+{running.Count - 1} more)" : "")}";
            CinebenchDetail = inst + "\n" + run;

            (CinebenchStatus, CinebenchLevel) = (running.Count > 0, current) switch
            {
                (true, _) => ("Running", "accent"),
                (false, { LooksLikeR23: false }) => ("Not R23?", "warn"),
                (false, not null) => ($"Ready · v{current.Version}", "ok"),
                _ => ("Not found", "bad"),
            };
            foreach (var r in running) r.Process.Dispose();
        }
        catch (Exception ex)
        {
            (CinebenchStatus, CinebenchLevel, CinebenchDetail) = ("Error", "bad", ex.Message);
            _log.Error("Detection failed", ex);
        }

        OcrAvailability = await Task.Run(() => _controller.Ocr.IsAvailable)
            ? "Reads the score from each screenshot with Windows OCR. Runs after capture only."
            : "Windows OCR not available: install an English language pack.";
    }

    private void BrowseOutput()
    {
        var dlg = new OpenFolderDialog { Title = "Select Benchmark_Results folder", InitialDirectory = Settings.OutputRoot };
        if (dlg.ShowDialog() == true)
        {
            Settings.OutputRoot = dlg.FolderName;
            RefreshSettings();
            LoadExistingResults();
        }
    }

    private void OpenOutput()
    {
        try
        {
            string folder = Path.Combine(Settings.OutputRoot, SanitizeForDisplay(Settings.DeviceName));
            if (!Directory.Exists(folder)) folder = Settings.OutputRoot;
            Directory.CreateDirectory(folder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Open folder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Calibrate(BenchmarkMode mode)
    {
        var running = _controller.Detector.FindRunning().Where(r => r.MainWindow != IntPtr.Zero).ToList();
        if (running.Count == 0)
        {
            MessageBox.Show("Start Cinebench R23 first, then calibrate.", "Calibration", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var target = running[0];
        int remaining = 5;
        string label = mode == BenchmarkMode.MultiCore ? "Multi" : "Single";
        CalibrationMessage = $"Hover over {label} Core Start · {remaining}";
        _calibrationTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _calibrationTimer.Tick += (_, _) =>
        {
            remaining--;
            if (remaining > 0)
            {
                CalibrationMessage = $"Hover over {label} Core Start · {remaining}";
                return;
            }
            _calibrationTimer!.Stop();
            _calibrationTimer = null;
            CommandManager.InvalidateRequerySuggested();

            var (root, _, _) = WindowHelper.WindowUnderCursor();
            var (x, y, inside) = WindowHelper.CursorInClient(target.MainWindow);
            if (root != target.MainWindow || !inside)
            {
                CalibrationMessage = "Cursor wasn't over Cinebench. Try again.";
                return;
            }
            var pt = new ClientPoint(x, y);
            if (mode == BenchmarkMode.MultiCore) Settings.MultiCoreStartPoint = pt; else Settings.SingleCoreStartPoint = pt;
            SaveSettings();
            RefreshSettings();
            CalibrationMessage = $"{label} Core saved ✓";
            _log.Info($"Calibrated {mode} start point at client ({x},{y}) in window \"{target.WindowTitle}\".");
        };
        _calibrationTimer.Start();
        CommandManager.InvalidateRequerySuggested();
    }

    private async void InspectUia()
    {
        var running = _controller.Detector.FindRunning().Where(r => r.MainWindow != IntPtr.Zero).ToList();
        if (running.Count == 0)
        {
            MessageBox.Show("Start Cinebench R23 first.", "UI Automation inspector", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var hwnd = running[0].MainWindow;
        Status = "Reading Cinebench UI Automation tree…";
        string dump = await Task.Run(() => CinebenchInteraction.DumpUiAutomationTree(hwnd));
        string folder = Path.Combine(Settings.OutputRoot, SanitizeForDisplay(Settings.DeviceName));
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, $"uia_tree_{DateTime.Now:yyyyMMdd-HHmmss}.txt");
        await File.WriteAllTextAsync(file, dump);
        Status = $"UI Automation tree saved to {file}";
        _log.Info($"UI Automation tree dumped to {file}");
        Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
    }

    private void LoadExistingResults()
    {
        try
        {
            Runs.Clear();
            foreach (var r in _controller.OpenExisting(Settings)) Runs.Add(new RunRow(r, OnScoreEdited));
            var last = Runs.LastOrDefault();
            LatestResult = last is null ? "" : DescribeResult(last.Result);
            RecomputeSummary();
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not load existing results: {ex.Message}");
        }
    }

    // ------------------------------------------------------------------ events --------

    private void ApplyProgress(ProgressInfo p)
    {
        _currentIteration = p.Iteration;
        _totalIterations = p.Total;
        string test = p.IsFollowUp ? "Single Core · auto" : p.Mode.DisplayName();
        if (test != _currentTest) { _currentTest = test; OnPropertyChanged(nameof(CurrentTest)); }
        Phase = p.Phase;
        Elapsed = p.RenderTime > TimeSpan.Zero
            ? $"{p.RenderTime:mm\\:ss}"
            : p.Elapsed > TimeSpan.Zero ? $"{p.Elapsed:mm\\:ss}" : "";
        CpuLoad = double.IsNaN(p.BusyCores) ? "" : $"CPU {p.BusyCores:0.0}/{Environment.ProcessorCount}";
        RaiseProgress();
    }

    private void OnRunRecorded(RunResult r)
    {
        var existing = Runs.FirstOrDefault(x => x.Result.SessionId == r.SessionId && x.Iteration == r.Iteration);
        var row = new RunRow(r, OnScoreEdited);
        if (existing is null) Runs.Add(row); else Runs[Runs.IndexOf(existing)] = row;

        RaiseProgress();
        LatestResult = DescribeResult(r);
        RecomputeSummary();
    }

    private void OnScoreEdited(RunRow row, double? score)
    {
        try
        {
            if (score is { } s && !ScoreParser.IsPlausible(s, row.Result.Mode))
                _log.Warn($"Run {row.Iteration}: manual score {s} is outside the usual range for {row.Result.Mode.DisplayName()}.");
            _controller.CorrectScore(row.Result.SessionId, row.Iteration, score);
            OnRunRecorded(row.Result);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Score correction", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ------------------------------------------------------------------ helpers -------

    private static string DescribeResult(RunResult r)
    {
        string test = r.Mode == BenchmarkMode.MultiCore ? "Multi" : "Single";
        string score = r.Score is { } s ? $"{N(s)} pts" : r.Status.ToString();
        return $"Last · {test} #{r.Iteration} · {score}";
    }

    private void RaiseProgress()
    {
        OnPropertyChanged(nameof(IterationText));
        OnPropertyChanged(nameof(IterationTotalText));
        OnPropertyChanged(nameof(OverallProgress));
        OnPropertyChanged(nameof(OverallProgressText));
    }

    private void RefreshSettings()
    {
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(MultiPointText));
        OnPropertyChanged(nameof(SinglePointText));
        OnPropertyChanged(nameof(MultiPointLevel));
        OnPropertyChanged(nameof(SinglePointLevel));
        OnPropertyChanged(nameof(CliMinDuration));
    }

    public void SaveSettings()
    {
        try { Settings.Save(); }
        catch (Exception ex) { _log.Warn($"Could not save settings: {ex.Message}"); }
    }

    private static AppSettings CloneSettings(AppSettings s) =>
        System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            System.Text.Json.JsonSerializer.Serialize(s, AppSettings.JsonOptions), AppSettings.JsonOptions)!;

    private static string SanitizeForDisplay(string name) => CinebenchAutomation.Core.FileUtil.SanitizeFileName(name);

    private static void SystemSounds() => System.Media.SystemSounds.Exclamation.Play();

    public bool ConfirmClose()
    {
        if (IsIdle) return true;
        return MessageBox.Show("A session is running. Close anyway? Progress is saved and can be resumed.",
            "Session running", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    public void Dispose()
    {
        _controller.Stop();
        SaveSettings();
        _log.Dispose();
    }
}
