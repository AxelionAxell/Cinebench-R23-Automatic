namespace CinebenchAutomation.Core.Models;

/// <summary>Cinebench R23 CPU test to run.</summary>
public enum BenchmarkMode
{
    MultiCore,
    SingleCore,
}

/// <summary>How each iteration is started.</summary>
public enum LaunchMode
{
    /// <summary>
    /// Drive the Cinebench GUI: press the Start button (UI Automation if exposed, otherwise a calibrated click),
    /// detect completion from process CPU activity, then screenshot the window with the score visible.
    /// </summary>
    Gui,

    /// <summary>
    /// Launch Cinebench once per iteration with a command-line test flag. Cinebench quits when the test ends,
    /// so completion = process exit and the score comes from console output. No score screenshot is possible.
    /// </summary>
    CommandLine,
}

public enum ClickMethod
{
    /// <summary>Restore/focus the Cinebench window and send a real mouse click (SendInput).</summary>
    SendInput,

    /// <summary>Post WM_LBUTTONDOWN/UP to the window. Does not move the cursor; not every UI toolkit accepts it.</summary>
    PostMessage,
}

public enum ScreenshotMethod
{
    /// <summary>PrintWindow first; falls back to a screen copy if the result is blank.</summary>
    Auto,
    PrintWindow,
    ScreenCopy,
}

public enum RunStatus
{
    Completed,
    ConfirmedManually,
    Failed,
    Skipped,
    Aborted,
}

public enum ScoreSource
{
    None,
    Console,
    Ocr,
    Manual,
}

public enum ControllerState
{
    Idle,
    Preparing,
    Running,
    PausePending,
    Paused,
    WaitingForConfirmation,
    Stopping,
    Finished,
    Faulted,
}

public static class BenchmarkModeExtensions
{
    public static string DisplayName(this BenchmarkMode mode) =>
        mode == BenchmarkMode.MultiCore ? "CPU (Multi Core)" : "CPU (Single Core)";

    public static string ShortName(this BenchmarkMode mode) =>
        mode == BenchmarkMode.MultiCore ? "MultiCore" : "SingleCore";

    /// <summary>Command-line flag documented by Maxon for Cinebench R23.</summary>
    public static string CommandLineFlag(this BenchmarkMode mode) =>
        mode == BenchmarkMode.MultiCore ? "g_CinebenchCpuXTest=true" : "g_CinebenchCpu1Test=true";
}
