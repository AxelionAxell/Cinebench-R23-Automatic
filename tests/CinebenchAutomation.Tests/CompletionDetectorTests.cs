using CinebenchAutomation.Core.Services;

namespace CinebenchAutomation.Tests;

/// <summary>
/// Simulated time + CPU: each Delay advances the clock and adds (cores × seconds) of CPU time
/// according to a scripted load profile. Lets us exercise the state machine deterministically.
/// </summary>
internal sealed class SimulatedCinebench : IClock, ICpuSampler
{
    private readonly Func<double, double> _coresAt; // seconds since start → logical cores in use
    private readonly double? _exitAt;
    private double _t;
    private double _cpu;

    public SimulatedCinebench(Func<double, double> coresAt, double? exitAt = null)
    {
        _coresAt = coresAt;
        _exitAt = exitAt;
    }

    public DateTime UtcNow => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(_t);

    public Task Delay(TimeSpan delay, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // integrate in 0.1 s steps
        double end = _t + delay.TotalSeconds;
        while (_t < end - 1e-9)
        {
            double step = Math.Min(0.1, end - _t);
            _cpu += _coresAt(_t) * step;
            _t += step;
        }
        return Task.CompletedTask;
    }

    public bool HasExited => _exitAt is { } e && _t >= e;
    public TimeSpan TotalProcessorTime => TimeSpan.FromSeconds(_cpu);
}

public class CompletionDetectorTests
{
    private static CompletionOptions Opts(double busyCores = 8) => new(
        SampleInterval: TimeSpan.FromSeconds(2),
        StartTimeout: TimeSpan.FromSeconds(60),
        RunTimeout: TimeSpan.FromMinutes(45),
        MinimumBusy: TimeSpan.FromSeconds(20),
        IdleConfirm: TimeSpan.FromSeconds(10),
        BusyCores: busyCores,
        IdleCores: 0.25);

    private static Task<CompletionResult> Run(SimulatedCinebench sim, CompletionOptions o) =>
        new BenchmarkCompletionDetector(sim).WaitForCompletionAsync(sim, o, null, CancellationToken.None);

    [Fact]
    public async Task Multi_core_run_completes_after_idle_confirmation()
    {
        // idle 3 s, render 16 cores for 600 s, then idle.
        var sim = new SimulatedCinebench(t => t < 3 ? 0.05 : t < 603 ? 16 : 0.02);
        var r = await Run(sim, Opts());

        Assert.Equal(CompletionOutcome.Completed, r.Outcome);
        Assert.InRange(r.RenderDuration.TotalSeconds, 596, 606);
        Assert.InRange(r.TotalElapsed.TotalSeconds, 610, 620); // ~10 s idle confirmation after render end
    }

    [Fact]
    public async Task Short_dips_between_passes_do_not_end_the_run()
    {
        // R23 minimum-duration mode: passes of ~60 s with 3 s scene reloads (low CPU) in between.
        double Load(double t)
        {
            if (t < 2) return 0.05;
            if (t >= 362) return 0.02;
            double inPass = (t - 2) % 63;
            return inPass < 60 ? 16 : 0.1;
        }
        var sim = new SimulatedCinebench(Load);
        var r = await Run(sim, Opts());

        Assert.Equal(CompletionOutcome.Completed, r.Outcome);
        Assert.True(r.RenderDuration.TotalSeconds > 340, $"Render duration {r.RenderDuration.TotalSeconds}s ended at a pass gap");
    }

    [Fact]
    public async Task Single_core_run_uses_absolute_core_threshold()
    {
        var sim = new SimulatedCinebench(t => t < 4 ? 0.05 : t < 300 ? 1.0 : 0.03);
        var r = await Run(sim, Opts(busyCores: 0.7));
        Assert.Equal(CompletionOutcome.Completed, r.Outcome);
        Assert.InRange(r.RenderDuration.TotalSeconds, 290, 300);
    }

    [Fact]
    public async Task No_cpu_rise_reports_start_timeout()
    {
        var sim = new SimulatedCinebench(_ => 0.05);
        var r = await Run(sim, Opts());
        Assert.Equal(CompletionOutcome.StartTimeout, r.Outcome);
    }

    [Fact]
    public async Task Very_short_render_is_ambiguous_not_completed()
    {
        // User pressed Stop in Cinebench after 8 s.
        var sim = new SimulatedCinebench(t => t is >= 2 and < 10 ? 16 : 0.02);
        var r = await Run(sim, Opts());
        Assert.Equal(CompletionOutcome.Ambiguous, r.Outcome);
    }

    [Fact]
    public async Task Process_exit_mid_run_is_reported()
    {
        var sim = new SimulatedCinebench(t => 16, exitAt: 120);
        var r = await Run(sim, Opts());
        Assert.Equal(CompletionOutcome.ProcessExited, r.Outcome);
    }

    [Fact]
    public async Task Endless_load_hits_run_timeout()
    {
        var sim = new SimulatedCinebench(_ => 16);
        var o = Opts() with { RunTimeout = TimeSpan.FromMinutes(5) };
        var r = await Run(sim, o);
        Assert.Equal(CompletionOutcome.RunTimeout, r.Outcome);
        Assert.InRange(r.RenderDuration.TotalMinutes, 5, 5.1);
    }

    [Fact]
    public async Task Wait_for_idle_returns_true_once_quiet()
    {
        var sim = new SimulatedCinebench(t => t < 20 ? 6 : 0.01); // start-up load, then quiet
        var det = new BenchmarkCompletionDetector(sim);
        bool idle = await det.WaitForIdleAsync(sim, 0.25, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3),
            TimeSpan.FromMinutes(2), CancellationToken.None);
        Assert.True(idle);
        Assert.InRange((sim.UtcNow - new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds, 23, 25);
    }
}
