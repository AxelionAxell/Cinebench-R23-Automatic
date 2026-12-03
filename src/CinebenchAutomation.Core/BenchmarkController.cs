using System.Diagnostics;
using CinebenchAutomation.Core.Models;
using CinebenchAutomation.Core.Services;

namespace CinebenchAutomation.Core;

public enum ManualDecision
{
    /// <summary>The run did finish correctly: capture it now and record it as manually confirmed.</summary>
    AcceptAsCompleted,
    Retry,
    Skip,
    StopSession,
}

public sealed record ConfirmationRequest(int Iteration, string Reason, bool CanAcceptAsCompleted);

public sealed record ProgressInfo(
    BenchmarkMode Mode, bool IsFollowUp,
    int Iteration, int Total, int CompletedRuns, string Phase,
    TimeSpan Elapsed, double BusyCores, TimeSpan RenderTime);

/// <summary>
/// Runs a benchmark session: for each iteration, start Cinebench, detect completion, capture, record, cool down.
/// Has no UI dependencies. Events are raised on worker threads; the UI layer marshals them.
///
/// Rules:
///  • Nothing heavy happens while Cinebench renders: the controller only awaits the detector's timer.
///  • Screenshot, OCR, CSV and summary work happen after completion (OCR overlaps the cool-down).
///  • Uncertain results never get recorded silently: the controller pauses and asks a human.
///  • Cinebench settings and Windows power settings are never modified.
/// </summary>
public sealed class BenchmarkController
{
    private readonly LoggingService _log;
    private readonly CinebenchDetector _detector;
    private readonly CinebenchInteraction _interaction;
    private readonly BenchmarkCompletionDetector _completion;
    private readonly ScreenshotService _screenshots;
    private readonly OcrService _ocr;
    private readonly ReportGenerator _reports;
    private readonly CommandLineRunner _cli;

    private CancellationTokenSource? _cts;
    private TaskCompletionSource? _resumeTcs;
    private TaskCompletionSource<ManualDecision>? _confirmTcs;
    private volatile bool _pauseRequested;
    private CinebenchInstance? _instance;
    private AppSettings _s = new();
    private SessionState _session = new();

    public ControllerState State { get; private set; } = ControllerState.Idle;
    public ResultManager? Results { get; private set; }
    public string? CurrentSessionId => _session.SessionId;

    public event Action<ControllerState>? StateChanged;
    public event Action<string>? StatusChanged;
    public event Action<ProgressInfo>? ProgressChanged;
    public event Action<RunResult>? RunRecorded;
    public event Action<ConfirmationRequest>? ConfirmationRequired;
    public event Action<BenchmarkStatistics>? StatisticsUpdated;

    public BenchmarkController(LoggingService log, IClock? clock = null)
    {
        _log = log;
        _detector = new CinebenchDetector(log);
        _interaction = new CinebenchInteraction(log);
        _completion = new BenchmarkCompletionDetector(clock);
        _screenshots = new ScreenshotService(log);
        _ocr = new OcrService(log);
        _reports = new ReportGenerator();
        _cli = new CommandLineRunner(log);
    }

    public CinebenchDetector Detector => _detector;
    public OcrService Ocr => _ocr;

    // ---------------------------------------------------------------- public controls ----

    /// <summary>Returns an unfinished session for this device/mode that can be resumed, if any.</summary>
    public static SessionState? FindResumableSession(AppSettings s)
    {
        var rm = new ResultManager(s.OutputRoot, s.DeviceName);
        var st = rm.LoadSessionState();
        // A pending Single Core follow-up is resumable from either mode selection: it belongs to the Multi Core session.
        return st is { IsFinished: false } && (st.Mode == s.Mode || st.IsFollowUp) && st.NextIteration <= st.TotalIterations
            ? st : null;
    }

    /// <summary>Open the result folder of a device while idle (to view or correct the last session).</summary>
    public IReadOnlyList<RunResult> OpenExisting(AppSettings s)
    {
        if (State is not (ControllerState.Idle or ControllerState.Finished or ControllerState.Faulted)) return [];
        Results = new ResultManager(s.OutputRoot, s.DeviceName);
        _session = Results.LoadSessionState() ?? new SessionState();
        PublishStats();
        return ResultsForCurrentGroup();
    }

    /// <summary>Results of the current session plus its parent Multi Core session (for a follow-up), oldest first.</summary>
    private IReadOnlyList<RunResult> ResultsForCurrentGroup()
    {
        if (Results is null) return [];
        var ids = new HashSet<string> { _session.SessionId };
        if (!string.IsNullOrEmpty(_session.ParentSessionId)) ids.Add(_session.ParentSessionId);
        return Results.AllResults.Where(r => ids.Contains(r.SessionId))
            .OrderBy(r => r.Timestamp).ThenBy(r => r.Iteration).ToList();
    }

    public void RequestPause()
    {
        if (State is ControllerState.Running or ControllerState.Preparing)
        {
            _pauseRequested = true;
            SetState(ControllerState.PausePending);
            Status("Pausing after this run.");
        }
    }

    public void Resume()
    {
        _pauseRequested = false;
        if (State == ControllerState.PausePending) SetState(ControllerState.Running);
        _resumeTcs?.TrySetResult();
    }

    public void Stop()
    {
        if (State is ControllerState.Idle or ControllerState.Finished or ControllerState.Faulted) return;
        SetState(ControllerState.Stopping);
        Status("Stopping. Cinebench keeps rendering until you stop it there.");
        _cts?.Cancel();
    }

    public void Confirm(ManualDecision decision) => _confirmTcs?.TrySetResult(decision);

    /// <summary>Manual score correction from the UI.</summary>
    public void CorrectScore(string sessionId, int iteration, double? score)
    {
        if (Results is null) return;
        Results.UpdateScore(sessionId, iteration, score, "score corrected manually");
        _reports.WriteSummaryCsv(Results);
        _log.Info($"Run {iteration}: score manually set to {(score?.ToString() ?? "(empty)")}");
        PublishStats();
    }

    // ---------------------------------------------------------------- session loop -------

    public async Task RunSessionAsync(AppSettings settings, SessionState? resume)
    {
        if (State is not (ControllerState.Idle or ControllerState.Finished or ControllerState.Faulted))
            throw new InvalidOperationException("A session is already running.");

        _s = settings;
        _cts = new CancellationTokenSource();
        _pauseRequested = false;
        var ct = _cts.Token;
        var me = Process.GetCurrentProcess();
        var originalPriority = me.PriorityClass;

        try
        {
            SetState(ControllerState.Preparing);
            Results = new ResultManager(_s.OutputRoot, _s.DeviceName);
            _log.SetLogFile(Results.SessionLogPath);

            _session = resume ?? new SessionState
            {
                SessionId = DateTime.Now.ToString("yyyyMMdd-HHmmss"),
                DeviceName = _s.DeviceName,
                Mode = _s.Mode,
                LaunchMode = _s.LaunchMode,
                TotalIterations = _s.Iterations,
                CreatedUtc = DateTime.UtcNow,
                FollowUpSingleCoreRuns = _s.Mode == BenchmarkMode.MultiCore ? Math.Max(0, _s.FollowUpSingleCoreRuns) : 0,
            };
            if (resume is null) Results.SaveSessionState(_session);

            LogSessionStart(resume is null ? "Session started" : "Session resumed");

            if (_s.LowerOwnPriorityDuringRun)
            {
                try { me.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* not critical */ }
            }

            PublishStats();
            SetState(_pauseRequested ? ControllerState.PausePending : ControllerState.Running);

            bool done = await RunIterationsAsync(ct);

            // Multi Core finished → automatic Single Core follow-up (its own session id, stats and summary row).
            if (done && !_session.IsFollowUp && _session.Mode == BenchmarkMode.MultiCore && _session.FollowUpSingleCoreRuns > 0)
            {
                CompleteSession();
                var parent = _session;
                // Saved before anything else, so a crash from here on resumes straight into the follow-up.
                _session = new SessionState
                {
                    SessionId = parent.SessionId + "-SC",
                    DeviceName = parent.DeviceName,
                    Mode = BenchmarkMode.SingleCore,
                    LaunchMode = parent.LaunchMode,
                    TotalIterations = parent.FollowUpSingleCoreRuns,
                    CreatedUtc = DateTime.UtcNow,
                    IsFollowUp = true,
                    ParentSessionId = parent.SessionId,
                };
                Results.SaveSessionState(_session);

                if (_s.CooldownSeconds > 0) await CooldownAsync(1, "Cool-down before Single Core", ct);
                await WaitIfPausedAsync(ct);
                LogSessionStart("Single Core follow-up started");
                Status("Multi Core done. Starting Single Core.");
                done = await RunIterationsAsync(ct);
            }

            if (done)
            {
                CompleteSession();
                Status("Session finished.");
                SetState(ControllerState.Finished);
            }
            else
            {
                FinishStopped();
            }
        }
        catch (OperationCanceledException)
        {
            FinishStopped();
        }
        catch (Exception ex)
        {
            _log.Error("Session failed with an unexpected error", ex);
            Status($"Error: {ex.Message}. Progress saved.");
            SetState(ControllerState.Faulted);
        }
        finally
        {
            try { me.PriorityClass = originalPriority; } catch { /* ignore */ }
            if (Results is not null)
            {
                try { _reports.WriteSummaryCsv(Results); } catch (Exception ex) { _log.Warn($"Summary write failed: {ex.Message}"); }
            }
            _cts.Dispose();
            _cts = null;
        }
    }

    /// <summary>Runs the remaining iterations of the current session. True when all completed (not stopped).</summary>
    private async Task<bool> RunIterationsAsync(CancellationToken ct)
    {
        for (int i = _session.NextIteration; i <= _session.TotalIterations; i++)
        {
            await WaitIfPausedAsync(ct);
            ct.ThrowIfCancellationRequested();

            var result = await RunIterationAsync(i, ct);
            Results!.Add(result);
            _log.Info($"{_session.Mode.DisplayName()} run {i}/{_session.TotalIterations} recorded: {result.Status}, " +
                      $"score {(result.Score?.ToString("0.##") ?? "n/a")}, {result.ScreenshotFile}");
            RunRecorded?.Invoke(result);

            if (result.Status == RunStatus.Aborted) break;

            _session.NextIteration = i + 1;
            Results.SaveSessionState(_session);

            // Post-run work overlaps the cool-down; the next run starts only after both are done.
            var ocrTask = RunOcrIfEnabledAsync(result, ct);
            var cooldown = i < _session.TotalIterations && _s.CooldownSeconds > 0
                ? CooldownAsync(i + 1, "Cool-down", ct)
                : Task.CompletedTask;
            await Task.WhenAll(ocrTask, cooldown);

            _reports.WriteSummaryCsv(Results);
            PublishStats();
        }
        return !ct.IsCancellationRequested && _session.NextIteration > _session.TotalIterations;
    }

    private void CompleteSession()
    {
        _session.IsFinished = true;
        Results!.SaveSessionState(_session);
        _reports.WriteSummaryCsv(Results);
        var stats = PublishStats();
        _log.Info($"{_session.Mode.DisplayName()} session {_session.SessionId} finished. " +
                  ReportGenerator.FormatSummary(stats, Results.ResultsForSession(_session.SessionId).Count));
    }

    private void LogSessionStart(string what)
    {
        _log.Info(new string('=', 70));
        _log.Info($"{what}: {_session.SessionId} | device \"{_session.DeviceName}\" | {_session.Mode.DisplayName()} | " +
                  $"{_session.LaunchMode} | runs {_session.NextIteration}..{_session.TotalIterations}" +
                  (_session.FollowUpSingleCoreRuns > 0 ? $" | then {_session.FollowUpSingleCoreRuns} Single Core" : "") +
                  $" | {Environment.ProcessorCount} logical CPUs | output {Results!.DeviceFolder}");
    }

    private void FinishStopped()
    {
        if (Results is not null) Results.SaveSessionState(_session);
        _log.Info($"Session stopped by user at run {_session.NextIteration}/{_session.TotalIterations}. It can be resumed.");
        Status("Stopped. Start to resume.");
        SetState(ControllerState.Idle);
    }

    // ---------------------------------------------------------------- one iteration ------

    private enum AttemptKind { Success, Retryable, NeedsHuman }

    private sealed record Attempt(AttemptKind Kind, RunResult? Result, string Reason, bool CanAccept = false);

    private async Task<RunResult> RunIterationAsync(int iteration, CancellationToken ct)
    {
        int autoRetries = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Attempt attempt;
            var started = DateTime.Now;
            try
            {
                attempt = _session.LaunchMode == LaunchMode.Gui
                    ? await RunGuiOnceAsync(iteration, ct)
                    : await RunCliOnceAsync(iteration, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return NewResult(iteration, RunStatus.Aborted, started, "Stopped by user during the run.");
            }
            catch (Exception ex)
            {
                _log.Error($"Run {iteration}: unexpected error", ex);
                attempt = new Attempt(AttemptKind.NeedsHuman, null, $"Unexpected error: {ex.Message}");
            }

            if (attempt.Kind == AttemptKind.Success) return attempt.Result!;

            if (attempt.Kind == AttemptKind.Retryable && autoRetries < _s.MaxAutoRetries)
            {
                autoRetries++;
                _log.Warn($"Run {iteration}: {attempt.Reason} Retrying automatically ({autoRetries}/{_s.MaxAutoRetries}).");
                Status($"Run {iteration}: retrying…");
                continue;
            }

            _log.Warn($"Run {iteration}: needs manual decision: {attempt.Reason}");
            var decision = await AskUserAsync(new ConfirmationRequest(iteration, attempt.Reason, attempt.CanAccept), ct);
            _log.Info($"Run {iteration}: user chose {decision}.");

            switch (decision)
            {
                case ManualDecision.AcceptAsCompleted:
                    return await AcceptManuallyAsync(iteration, started, attempt.Reason, ct);
                case ManualDecision.Retry:
                    if (_session.LaunchMode == LaunchMode.CommandLine) _cli.KillStartedProcesses();
                    autoRetries = 0;
                    continue;
                case ManualDecision.Skip:
                    if (_session.LaunchMode == LaunchMode.CommandLine) _cli.KillStartedProcesses();
                    return NewResult(iteration, RunStatus.Skipped, started, $"Skipped by user: {attempt.Reason}");
                default:
                    if (_session.LaunchMode == LaunchMode.CommandLine) _cli.KillStartedProcesses();
                    _cts?.Cancel();
                    return NewResult(iteration, RunStatus.Aborted, started, $"Session stopped by user: {attempt.Reason}");
            }
        }
    }

    private async Task<Attempt> RunGuiOnceAsync(int iteration, CancellationToken ct)
    {
        Phase(iteration, "Locating Cinebench");
        var inst = await EnsureCinebenchAsync(ct);
        if (inst is null)
            return new Attempt(AttemptKind.NeedsHuman, null,
                "Cinebench is not running and no valid Cinebench.exe path is configured. Start Cinebench R23 (or set the path), then choose Retry.");

        var sampler = new ProcessCpuSampler(inst.Process);

        // Gate: only press Start when Cinebench is idle. In R23 the Start button turns into Stop while rendering.
        Phase(iteration, "Waiting for Cinebench to be idle");
        bool idle = await _completion.WaitForIdleAsync(sampler, _s.IdleCores, TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(2), ct);
        if (sampler.HasExited)
            return new Attempt(AttemptKind.Retryable, null, "Cinebench exited before the run started.");
        if (!idle)
            return new Attempt(AttemptKind.NeedsHuman, null,
                "Cinebench stayed busy for 2 minutes before the run, so it may still be rendering. Wait for it to finish (or stop it in Cinebench), then choose Retry.");

        // Alternate the click method on automatic retries if the first one did not register.
        Phase(iteration, "Starting benchmark");
        var trigger = _interaction.TriggerStart(inst.MainWindow, _session.Mode, _s, _s.ClickMethod);
        _log.Info($"Run {iteration}: start trigger via {trigger.Method}: {trigger.Detail}");
        if (!trigger.Sent)
            return new Attempt(AttemptKind.NeedsHuman, null, $"Could not press Start: {trigger.Detail}");

        var runStart = DateTime.Now;
        var opts = CompletionOptions.From(_s, _session.Mode);
        var progress = new ActionProgress<ActivitySample>(a =>
            Report(iteration, a.Phase == DetectorPhase.WaitingForStart ? "Waiting for render to start" : "Rendering",
                a.Elapsed, a.BusyCores, a.RenderTime));

        Phase(iteration, "Rendering");
        var res = await _completion.WaitForCompletionAsync(sampler, opts, progress, ct);
        _log.Info($"Run {iteration}: detector → {res.Outcome}: {res.Detail}");

        switch (res.Outcome)
        {
            case CompletionOutcome.Completed:
                Phase(iteration, "Capturing screenshot");
                await Task.Delay(_s.ScreenshotSettleMilliseconds, ct);
                var r = NewResult(iteration, RunStatus.Completed, runStart, "");
                r.DurationSeconds = Math.Round(res.RenderDuration.TotalSeconds);
                CaptureInto(r, inst.MainWindow);
                return new Attempt(AttemptKind.Success, r, "");

            case CompletionOutcome.StartTimeout:
                return new Attempt(AttemptKind.Retryable, null,
                    $"The benchmark did not start ({res.Detail}). The Start click may have missed; re-check calibration.");

            case CompletionOutcome.ProcessExited:
                _instance = null;
                return new Attempt(AttemptKind.Retryable, null, "Cinebench closed or crashed during the run; this run is discarded.");

            case CompletionOutcome.RunTimeout:
                return new Attempt(AttemptKind.NeedsHuman, null,
                    $"{res.Detail} Check Cinebench. If the score is shown, choose 'Completed'; otherwise stop it in Cinebench and Retry.",
                    CanAccept: true);

            default: // Ambiguous
                return new Attempt(AttemptKind.NeedsHuman, null,
                    $"{res.Detail} If Cinebench shows a valid final score, choose 'Completed'; otherwise Retry.", CanAccept: true);
        }
    }

    private async Task<Attempt> RunCliOnceAsync(int iteration, CancellationToken ct)
    {
        string exe = _s.CinebenchPath;
        if (!File.Exists(exe))
            return new Attempt(AttemptKind.NeedsHuman, null, "Command-line mode needs a valid Cinebench.exe path. Set it, then Retry.");
        if (_detector.FindRunning().Count > 0)
            return new Attempt(AttemptKind.NeedsHuman, null,
                "Another Cinebench instance is running; close it so it does not compete for CPU, then Retry.");

        Phase(iteration, "Rendering (command line)");
        var runStart = DateTime.Now;
        var timeout = TimeSpan.FromMinutes(_s.RunTimeoutMinutes) + TimeSpan.FromSeconds(_s.StartTimeoutSeconds);
        var res = await _cli.RunAsync(exe, _session.Mode, _s.CommandLineMinimumDurationSeconds, timeout,
            TimeSpan.FromSeconds(Math.Max(1, _s.SampleIntervalSeconds)),
            el => Report(iteration, "Rendering (command line)", el, double.NaN, el),
            ct);

        // Keep the console output as evidence (CLI mode cannot screenshot the score: Cinebench has already quit).
        string logName = $"CLI_{_session.SessionId}_Run_{iteration:00}.txt";
        try { File.WriteAllText(Path.Combine(Results!.DeviceFolder, logName), res.Output); }
        catch (Exception ex) { _log.Warn($"Could not save console output: {ex.Message}"); }

        if (!res.Exited)
            return new Attempt(AttemptKind.NeedsHuman, null,
                $"Cinebench did not exit within {timeout.TotalMinutes:0} minutes. Retry or Skip will close the Cinebench instance this tool started.");

        if (res.Score is { } score)
        {
            var r = NewResult(iteration, RunStatus.Completed, runStart, $"console log {logName}");
            r.Score = score;
            r.ScoreSource = ScoreSource.Console;
            r.DurationSeconds = Math.Round(res.Duration.TotalSeconds);
            return new Attempt(AttemptKind.Success, r, "");
        }

        if (res.Duration < TimeSpan.FromSeconds(_s.MinimumBusySeconds))
            return new Attempt(AttemptKind.Retryable, null,
                $"Cinebench exited after {res.Duration.TotalSeconds:0}s (code {res.ExitCode}) with no score. It probably crashed.");

        return new Attempt(AttemptKind.NeedsHuman, null,
            $"Cinebench ran {res.Duration.TotalSeconds:0}s and exited (code {res.ExitCode}) but printed no score (see {logName}). " +
            "Choose 'Completed' to record the run and type the score manually, or Retry.", CanAccept: true);
    }

    private async Task<RunResult> AcceptManuallyAsync(int iteration, DateTime started, string reason, CancellationToken ct)
    {
        var r = NewResult(iteration, RunStatus.ConfirmedManually, started, $"Confirmed manually after: {reason}");
        if (_session.LaunchMode == LaunchMode.Gui && _instance is not null && WindowHelper.IsAlive(_instance.MainWindow))
        {
            await Task.Delay(_s.ScreenshotSettleMilliseconds, ct);
            CaptureInto(r, _instance.MainWindow);
        }
        return r;
    }

    private void CaptureInto(RunResult r, IntPtr hwnd)
    {
        try
        {
            // A fresh device folder gets Run_NN = iteration; a later session in the same folder continues numbering.
            // The Single Core follow-up gets its own name series (SingleCore_Run_01.png) so Run_01…Run_10 stay Multi Core.
            string prefix = _session.IsFollowUp ? ResultManager.FollowUpPrefix : ResultManager.DefaultPrefix;
            bool prefixUnusedByOtherSessions = !Results!.AllResults.Any(x =>
                x.SessionId != r.SessionId && x.ScreenshotFile.StartsWith(prefix + "_", StringComparison.OrdinalIgnoreCase));
            string path = Results.NextScreenshotPath(prefixUnusedByOtherSessions ? r.Iteration : null, prefix);
            var cap = _screenshots.Capture(hwnd, path, _s);
            r.ScreenshotFile = Path.GetFileName(cap.FilePath);
            _log.Info($"Run {r.Iteration}: screenshot {r.ScreenshotFile} ({cap.Width}x{cap.Height}, {cap.Method})");
        }
        catch (Exception ex)
        {
            _log.Error($"Run {r.Iteration}: screenshot failed", ex);
            r.Notes = AppendNote(r.Notes, $"screenshot failed: {ex.Message}");
        }
    }

    private async Task RunOcrIfEnabledAsync(RunResult r, CancellationToken ct)
    {
        if (!_s.EnableOcr || r.Score is not null || string.IsNullOrEmpty(r.ScreenshotFile)) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            var o = await _ocr.ExtractScoreAsync(Path.Combine(Results!.DeviceFolder, r.ScreenshotFile), r.Mode, timeout.Token);
            if (o.Score is { } score)
            {
                r.Score = score;
                r.ScoreSource = ScoreSource.Ocr;
                if (!o.Confident) r.Notes = AppendNote(r.Notes, "OCR low confidence: please verify");
                _log.Info($"Run {r.Iteration}: OCR score {score} ({(o.Confident ? "confident" : "LOW confidence")}). {o.Detail}");
            }
            else
            {
                r.Notes = AppendNote(r.Notes, "OCR found no score: enter manually");
                _log.Warn($"Run {r.Iteration}: OCR found no score. {o.Detail}");
            }
            Results.Add(r);
            RunRecorded?.Invoke(r);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _log.Warn($"Run {r.Iteration}: OCR timed out; enter score manually.");
        }
    }

    private async Task<CinebenchInstance?> EnsureCinebenchAsync(CancellationToken ct)
    {
        if (_instance is not null && !_instance.Process.HasExited && WindowHelper.IsAlive(_instance.MainWindow))
            return _instance;

        _instance = null;
        var running = _detector.FindRunning().Where(r => r.MainWindow != IntPtr.Zero).ToList();
        if (running.Count > 1) _log.Warn($"{running.Count} Cinebench instances are running; using PID {running[0].Process.Id}. Close the others for clean results.");
        if (running.Count > 0)
        {
            _instance = running[0];
            _log.Info($"Using running Cinebench PID {_instance.Process.Id}: \"{_instance.WindowTitle}\" {_instance.ExePath}");
            return _instance;
        }

        if (!File.Exists(_s.CinebenchPath)) return null;

        _instance = await _detector.LaunchGuiAsync(_s.CinebenchPath, TimeSpan.FromSeconds(90), ct);
        _log.Info($"Cinebench started, PID {_instance.Process.Id}, window \"{_instance.WindowTitle}\". Waiting for start-up to settle.");
        await _completion.WaitForIdleAsync(new ProcessCpuSampler(_instance.Process), _s.IdleCores,
            TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(2), ct);
        return _instance;
    }

    // ---------------------------------------------------------------- helpers -----------

    private async Task WaitIfPausedAsync(CancellationToken ct)
    {
        if (!_pauseRequested) return;
        _resumeTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SetState(ControllerState.Paused);
        Status("Paused.");
        _log.Info("Paused between runs.");
        await _resumeTcs.Task.WaitAsync(ct);
        _log.Info("Resumed.");
        SetState(ControllerState.Running);
    }

    private async Task<ManualDecision> AskUserAsync(ConfirmationRequest req, CancellationToken ct)
    {
        _confirmTcs = new TaskCompletionSource<ManualDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = State;
        SetState(ControllerState.WaitingForConfirmation);
        Status($"Run {req.Iteration} needs your decision.");
        ConfirmationRequired?.Invoke(req);
        try
        {
            return await _confirmTcs.Task.WaitAsync(ct);
        }
        finally
        {
            if (State == ControllerState.WaitingForConfirmation)
                SetState(_pauseRequested ? ControllerState.PausePending : ControllerState.Running);
        }
    }

    /// <summary>Cool-down before <paramref name="nextIteration"/> of the current session. Ends early if a pause is requested.</summary>
    private async Task CooldownAsync(int nextIteration, string label, CancellationToken ct)
    {
        var total = TimeSpan.FromSeconds(_s.CooldownSeconds);
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < total)
        {
            if (_pauseRequested) return; // pause takes over; the wait ends now
            var left = total - sw.Elapsed;
            Report(nextIteration, $"{label} ({left.TotalSeconds:0}s)", TimeSpan.Zero, double.NaN, TimeSpan.Zero);
            await Task.Delay(left < TimeSpan.FromSeconds(1) ? left : TimeSpan.FromSeconds(1), ct);
        }
    }

    private RunResult NewResult(int iteration, RunStatus status, DateTime started, string notes) => new()
    {
        SessionId = _session.SessionId,
        DeviceName = _session.DeviceName,
        Mode = _session.Mode,
        Iteration = iteration,
        Status = status,
        Timestamp = DateTime.Now,
        DurationSeconds = Math.Round((DateTime.Now - started).TotalSeconds),
        Notes = notes,
    };

    private BenchmarkStatistics PublishStats()
    {
        var stats = Results is null
            ? BenchmarkStatistics.Empty
            : _reports.Calculate(Results.ResultsForSession(_session.SessionId));
        StatisticsUpdated?.Invoke(stats);
        return stats;
    }

    private void Phase(int iteration, string phase)
    {
        Report(iteration, phase, TimeSpan.Zero, double.NaN, TimeSpan.Zero);
    }

    private void Report(int iteration, string phase, TimeSpan elapsed, double cores, TimeSpan render) =>
        ProgressChanged?.Invoke(new ProgressInfo(_session.Mode, _session.IsFollowUp, iteration, _session.TotalIterations,
            iteration - 1, phase, elapsed, cores, render));

    private void SetState(ControllerState s)
    {
        State = s;
        StateChanged?.Invoke(s);
    }

    private void Status(string message) => StatusChanged?.Invoke(message);

    private static string AppendNote(string existing, string add) =>
        string.IsNullOrEmpty(existing) ? add : $"{existing}; {add}";

    /// <summary>IProgress that invokes synchronously on the reporting thread (no SynchronizationContext capture).</summary>
    private sealed class ActionProgress<T>(Action<T> action) : IProgress<T>
    {
        public void Report(T value) => action(value);
    }
}
