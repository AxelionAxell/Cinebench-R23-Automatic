using System.Text.Json;
using System.Text.Json.Serialization;

namespace CinebenchAutomation.Core.Models;

/// <summary>A point relative to the client area of the Cinebench window, in physical pixels.</summary>
public sealed record ClientPoint(int X, int Y);

/// <summary>All user-configurable settings. Persisted as JSON in %LocalAppData%\CinebenchAutomation\settings.json.</summary>
public sealed class AppSettings
{
    public string DeviceName { get; set; } = Environment.MachineName;
    public string CinebenchPath { get; set; } = "";
    public string OutputRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Benchmark_Results");

    public BenchmarkMode Mode { get; set; } = BenchmarkMode.MultiCore;
    public LaunchMode LaunchMode { get; set; } = LaunchMode.Gui;
    public int Iterations { get; set; } = 10;

    /// <summary>
    /// After a Multi Core session completes, automatically run this many Single Core iterations
    /// (after the normal cool-down). 0 = off. Ignored when Mode is SingleCore.
    /// </summary>
    public int FollowUpSingleCoreRuns { get; set; } = 1;

    /// <summary>Wait between iterations (thermal settling). This is not used for completion detection.</summary>
    public int CooldownSeconds { get; set; } = 30;

    // ---- Completion detection -------------------------------------------------------------
    /// <summary>How often the Cinebench process CPU time is sampled (one GetProcessTimes call per sample).</summary>
    public double SampleIntervalSeconds { get; set; } = 2.0;

    /// <summary>Max time to wait for rendering to begin after pressing Start.</summary>
    public int StartTimeoutSeconds { get; set; } = 60;

    /// <summary>Max duration of one run. R23 defaults to a 10-minute minimum test duration, so keep this well above it.</summary>
    public int RunTimeoutMinutes { get; set; } = 45;

    /// <summary>Rendering must stay busy at least this long before an idle period can count as "finished".</summary>
    public int MinimumBusySeconds { get; set; } = 20;

    /// <summary>Continuous idle time that marks the end of a run (bridges the short dips between R23 passes).</summary>
    public int IdleConfirmSeconds { get; set; } = 10;

    /// <summary>Multi Core: run counts as rendering when the Cinebench process uses at least this fraction of all logical CPUs.</summary>
    public double MultiCoreBusyFraction { get; set; } = 0.5;

    /// <summary>Single Core: run counts as rendering when Cinebench uses at least this many logical CPUs' worth of time.</summary>
    public double SingleCoreBusyCores { get; set; } = 0.7;

    /// <summary>Cinebench is idle when it uses less than this many logical CPUs' worth of time.</summary>
    public double IdleCores { get; set; } = 0.25;

    /// <summary>Automatic retries for a run that crashed or never started, before asking the user.</summary>
    public int MaxAutoRetries { get; set; } = 1;

    // ---- GUI interaction ------------------------------------------------------------------
    public ClickMethod ClickMethod { get; set; } = ClickMethod.SendInput;
    /// <summary>Off by default: Cinebench R23.200 exposes only its title bar to UI Automation (verified), so a calibrated click is used.</summary>
    public bool PreferUiAutomation { get; set; } = false;
    public ClientPoint? MultiCoreStartPoint { get; set; }
    public ClientPoint? SingleCoreStartPoint { get; set; }

    // ---- Command-line mode ----------------------------------------------------------------
    /// <summary>
    /// Optional per-invocation g_CinebenchMinimumTestDuration value (seconds). Empty = not passed, so Cinebench
    /// uses its own setting. This flag affects only that invocation and is never set unless you enter a value.
    /// </summary>
    public int? CommandLineMinimumDurationSeconds { get; set; }

    // ---- Screenshots ----------------------------------------------------------------------
    public ScreenshotMethod ScreenshotMethod { get; set; } = ScreenshotMethod.Auto;
    public bool BringToFrontForScreenshot { get; set; } = true;

    /// <summary>Delay after completion before capture so Cinebench paints the final score.</summary>
    public int ScreenshotSettleMilliseconds { get; set; } = 1500;

    // ---- OCR ------------------------------------------------------------------------------
    public bool EnableOcr { get; set; } = false;

    // ---- Own footprint --------------------------------------------------------------------
    /// <summary>Lower this tool's own process priority while a session runs. Does not touch Cinebench or power settings.</summary>
    public bool LowerOwnPriorityDuringRun { get; set; } = true;

    // ---------------------------------------------------------------------------------------
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CinebenchAutomation", "settings.json");

    public static AppSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), JsonOptions) ?? new AppSettings();
        }
        catch (Exception)
        {
            // Corrupt settings: fall back to defaults rather than refusing to start.
        }
        return new AppSettings();
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        FileUtil.WriteAllTextAtomic(path, JsonSerializer.Serialize(this, JsonOptions));
    }

    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(DeviceName)) return "Device name is required.";
        if (Iterations is < 1 or > 1000) return "Iterations must be between 1 and 1000.";
        if (FollowUpSingleCoreRuns is < 0 or > 100) return "Follow-up Single Core runs must be between 0 and 100.";
        if (string.IsNullOrWhiteSpace(OutputRoot)) return "Output folder is required.";
        if (SampleIntervalSeconds is < 0.5 or > 30) return "Sample interval must be between 0.5 and 30 seconds.";
        if (IdleConfirmSeconds < SampleIntervalSeconds * 2) return "Idle confirm time must be at least two sample intervals.";
        if (RunTimeoutMinutes < 1) return "Run timeout must be at least 1 minute.";
        if (CooldownSeconds < 0) return "Cooldown cannot be negative.";
        return null;
    }
}
