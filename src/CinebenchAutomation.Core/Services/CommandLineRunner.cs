using System.Diagnostics;
using System.Text;
using CinebenchAutomation.Core.Models;

namespace CinebenchAutomation.Core.Services;

public sealed record CommandLineRunResult(
    bool Exited,
    int? ExitCode,
    double? Score,
    string Output,
    TimeSpan Duration);

/// <summary>
/// Runs one Cinebench test through the documented command line:
///   start "parentconsole" /b /wait Cinebench.exe g_CinebenchCpuXTest=true
/// Maxon documents the "start … parentconsole" wrapper as the way to get console output on Windows.
/// Cinebench quits when the test ends, so process exit is the completion signal.
/// </summary>
public sealed class CommandLineRunner
{
    private readonly LoggingService _log;
    private Process? _shell;
    private DateTime _launchTime;

    public CommandLineRunner(LoggingService log) => _log = log;

    public static string BuildArguments(string exePath, BenchmarkMode mode, int? minDurationSeconds)
    {
        var args = new StringBuilder();
        args.Append($"/c start \"parentconsole\" /b /wait \"{exePath}\" {mode.CommandLineFlag()}");
        if (minDurationSeconds is > 0) args.Append($" g_CinebenchMinimumTestDuration={minDurationSeconds}");
        return args.ToString();
    }

    public async Task<CommandLineRunResult> RunAsync(
        string exePath, BenchmarkMode mode, int? minDurationSeconds, TimeSpan timeout,
        TimeSpan reportInterval, Action<TimeSpan>? onTick, CancellationToken ct)
    {
        var output = new StringBuilder();
        var psi = new ProcessStartInfo("cmd.exe", BuildArguments(exePath, mode, minDurationSeconds))
        {
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
        };

        _launchTime = DateTime.Now;
        _log.Info($"CLI: cmd.exe {psi.Arguments}");
        var sw = Stopwatch.StartNew();
        _shell = Process.Start(psi) ?? throw new InvalidOperationException("Could not start cmd.exe");

        // Event-driven reads: no polling; callbacks fire only when Cinebench prints a line.
        _shell.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        _shell.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
        _shell.BeginOutputReadLine();
        _shell.BeginErrorReadLine();

        var exitTask = _shell.WaitForExitAsync(ct);
        while (!exitTask.IsCompleted)
        {
            var remaining = timeout - sw.Elapsed;
            if (remaining <= TimeSpan.Zero) break;
            var delay = remaining < reportInterval ? remaining : reportInterval;
            await Task.WhenAny(exitTask, Task.Delay(delay, ct));
            ct.ThrowIfCancellationRequested();
            onTick?.Invoke(sw.Elapsed);
        }

        bool exited = exitTask.IsCompletedSuccessfully;
        if (exited) await _shell.WaitForExitAsync(ct); // flush async readers
        string text;
        lock (output) text = output.ToString();

        return new CommandLineRunResult(exited, exited ? _shell.ExitCode : null,
            ScoreParser.ParseConsole(text, mode), text, sw.Elapsed);
    }

    /// <summary>Kill Cinebench processes that this runner started (used only after a timeout the user chose to retry/skip/stop).</summary>
    public void KillStartedProcesses()
    {
        foreach (var p in Process.GetProcessesByName(CinebenchDetector.ProcessName))
        {
            try
            {
                if (p.StartTime >= _launchTime.AddSeconds(-2))
                {
                    _log.Warn($"Killing Cinebench process {p.Id} started by command-line run.");
                    p.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) { _log.Warn($"Could not kill process {p.Id}: {ex.Message}"); }
            finally { p.Dispose(); }
        }
        try { if (_shell is { HasExited: false }) _shell.Kill(true); } catch { /* ignore */ }
    }
}
