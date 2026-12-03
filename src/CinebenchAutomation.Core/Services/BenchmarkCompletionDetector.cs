using System.Diagnostics;
using CinebenchAutomation.Core.Models;

namespace CinebenchAutomation.Core.Services;

/// <summary>Reads cumulative CPU time of the process being watched.</summary>
public interface ICpuSampler
{
    bool HasExited { get; }
    TimeSpan TotalProcessorTime { get; }
}

/// <summary>Production sampler: one GetProcessTimes call per read (Process.TotalProcessorTime).</summary>
public sealed class ProcessCpuSampler(Process process) : ICpuSampler
{
    public bool HasExited
    {
        get { try { return process.HasExited; } catch { return true; } }
    }

    public TimeSpan TotalProcessorTime
    {
        get
        {
            process.Refresh();
            return process.TotalProcessorTime;
        }
    }
}

/// <summary>Time source and delay, injectable so the state machine is unit-testable.</summary>
public interface IClock
{
    DateTime UtcNow { get; }
    Task Delay(TimeSpan delay, CancellationToken ct);
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly DateTime _origin = DateTime.UtcNow;
    // Monotonic: immune to wall-clock adjustments during a long session.
    public DateTime UtcNow => _origin + _sw.Elapsed;
    public Task Delay(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
}

public sealed record CompletionOptions(
    TimeSpan SampleInterval,
    TimeSpan StartTimeout,
    TimeSpan RunTimeout,
    TimeSpan MinimumBusy,
    TimeSpan IdleConfirm,
    double BusyCores,
    double IdleCores)
{
    public static CompletionOptions From(AppSettings s, BenchmarkMode mode) => new(
        TimeSpan.FromSeconds(s.SampleIntervalSeconds),
        TimeSpan.FromSeconds(s.StartTimeoutSeconds),
        TimeSpan.FromMinutes(s.RunTimeoutMinutes),
        TimeSpan.FromSeconds(s.MinimumBusySeconds),
        TimeSpan.FromSeconds(s.IdleConfirmSeconds),
        mode == BenchmarkMode.MultiCore
            ? Math.Max(1.0, Environment.ProcessorCount * s.MultiCoreBusyFraction)
            : s.SingleCoreBusyCores,
        s.IdleCores);
}

public enum DetectorPhase { WaitingForStart, Rendering, IdleCandidate }

public enum CompletionOutcome
{
    /// <summary>Rendered for at least MinimumBusy, then stayed idle for IdleConfirm.</summary>
    Completed,
    /// <summary>CPU never rose to the busy threshold. Start probably did not register.</summary>
    StartTimeout,
    /// <summary>Still busy after RunTimeout.</summary>
    RunTimeout,
    /// <summary>Process ended while being watched (crash, or user closed it).</summary>
    ProcessExited,
    /// <summary>Rendering stopped before MinimumBusy. Could be a user cancel. Needs a human.</summary>
    Ambiguous,
}

public readonly record struct ActivitySample(TimeSpan Elapsed, double BusyCores, DetectorPhase Phase, TimeSpan RenderTime);

public sealed record CompletionResult(
    CompletionOutcome Outcome,
    TimeSpan RenderDuration,
    TimeSpan TotalElapsed,
    double PeakCores,
    string Detail);

/// <summary>
/// Detects the start and end of a Cinebench render from the process CPU activity.
///
/// Why CPU activity: Cinebench R23's interface is drawn by Cinema 4D's own toolkit, which exposes
/// little or nothing to UI Automation, and the window title does not change while rendering. Process
/// CPU time is exact, comes from the OS, costs one syscall per sample, and needs no pixel access.
///
/// Logic:
///   WaitingForStart → Rendering  when usage ≥ BusyCores
///   Rendering → finished         when usage stays &lt; IdleCores for IdleConfirm (bridges short
///                                 scene-reload dips between R23's repeated passes) AND total busy
///                                 time ≥ MinimumBusy.
/// Anything unclear returns a non-Completed outcome so the controller can ask a human.
/// </summary>
public sealed class BenchmarkCompletionDetector
{
    private readonly IClock _clock;

    public BenchmarkCompletionDetector(IClock? clock = null) => _clock = clock ?? SystemClock.Instance;

    public async Task<CompletionResult> WaitForCompletionAsync(
        ICpuSampler sampler,
        CompletionOptions o,
        IProgress<ActivitySample>? progress,
        CancellationToken ct)
    {
        DateTime start = _clock.UtcNow;
        DateTime lastTime = start;
        TimeSpan lastCpu = sampler.TotalProcessorTime;

        var phase = DetectorPhase.WaitingForStart;
        DateTime? renderStart = null;
        DateTime? idleStart = null;
        TimeSpan busyAccum = TimeSpan.Zero;
        TimeSpan idleAccum = TimeSpan.Zero;
        double peak = 0;

        while (true)
        {
            await _clock.Delay(o.SampleInterval, ct);

            if (sampler.HasExited)
                return new(CompletionOutcome.ProcessExited, Span(renderStart, _clock.UtcNow), _clock.UtcNow - start, peak,
                    "Cinebench process exited while the run was being watched.");

            DateTime now = _clock.UtcNow;
            TimeSpan cpu = sampler.TotalProcessorTime;
            double wall = (now - lastTime).TotalSeconds;
            double cores = wall > 0 ? Math.Max(0, (cpu - lastCpu).TotalSeconds / wall) : 0;
            TimeSpan dt = now - lastTime;
            lastTime = now;
            lastCpu = cpu;
            peak = Math.Max(peak, cores);

            switch (phase)
            {
                case DetectorPhase.WaitingForStart:
                    if (cores >= o.BusyCores)
                    {
                        phase = DetectorPhase.Rendering;
                        renderStart = now - dt;
                        busyAccum = dt;
                    }
                    else if (now - start >= o.StartTimeout)
                    {
                        return new(CompletionOutcome.StartTimeout, TimeSpan.Zero, now - start, peak,
                            $"CPU usage never reached {o.BusyCores:0.0} cores within {o.StartTimeout.TotalSeconds:0}s (peak {peak:0.00}).");
                    }
                    break;

                case DetectorPhase.Rendering:
                case DetectorPhase.IdleCandidate:
                    if (cores < o.IdleCores)
                    {
                        if (phase == DetectorPhase.Rendering)
                        {
                            phase = DetectorPhase.IdleCandidate;
                            idleStart = now - dt;
                            idleAccum = TimeSpan.Zero;
                        }
                        idleAccum += dt;

                        if (idleAccum >= o.IdleConfirm)
                        {
                            var render = idleStart!.Value - renderStart!.Value;
                            if (busyAccum >= o.MinimumBusy)
                                return new(CompletionOutcome.Completed, render, now - start, peak,
                                    $"Rendered {render.TotalSeconds:0}s (busy {busyAccum.TotalSeconds:0}s, peak {peak:0.0} cores), idle {idleAccum.TotalSeconds:0}s.");
                            return new(CompletionOutcome.Ambiguous, render, now - start, peak,
                                $"Rendering stopped after only {busyAccum.TotalSeconds:0}s of busy time (minimum {o.MinimumBusy.TotalSeconds:0}s). It may have been cancelled.");
                        }
                    }
                    else
                    {
                        // Busy again, or in between thresholds (scene reload): not idle.
                        phase = DetectorPhase.Rendering;
                        idleStart = null;
                        idleAccum = TimeSpan.Zero;
                        if (cores >= o.BusyCores) busyAccum += dt;
                    }

                    if (renderStart is not null && now - renderStart.Value >= o.RunTimeout)
                        return new(CompletionOutcome.RunTimeout, now - renderStart.Value, now - start, peak,
                            $"Run still active after {o.RunTimeout.TotalMinutes:0} minutes.");
                    break;
            }

            progress?.Report(new ActivitySample(now - start, cores, phase, Span(renderStart, now)));
        }
    }

    /// <summary>
    /// Wait until the process has been quiet for <paramref name="quietFor"/> (e.g. after launch, before pressing Start).
    /// Returns false on timeout.
    /// </summary>
    public async Task<bool> WaitForIdleAsync(ICpuSampler sampler, double idleCores, TimeSpan interval,
        TimeSpan quietFor, TimeSpan timeout, CancellationToken ct)
    {
        DateTime start = _clock.UtcNow, last = start;
        TimeSpan lastCpu = sampler.TotalProcessorTime, quiet = TimeSpan.Zero;
        while (_clock.UtcNow - start < timeout)
        {
            await _clock.Delay(interval, ct);
            if (sampler.HasExited) return false;
            DateTime now = _clock.UtcNow;
            TimeSpan cpu = sampler.TotalProcessorTime;
            double wall = (now - last).TotalSeconds;
            double cores = wall > 0 ? (cpu - lastCpu).TotalSeconds / wall : 0;
            quiet = cores < idleCores ? quiet + (now - last) : TimeSpan.Zero;
            last = now;
            lastCpu = cpu;
            if (quiet >= quietFor) return true;
        }
        return false;
    }

    private static TimeSpan Span(DateTime? from, DateTime to) => from is null ? TimeSpan.Zero : to - from.Value;
}
