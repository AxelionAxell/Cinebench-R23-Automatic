using System.Diagnostics;

namespace CinebenchAutomation.Core.Services;

public sealed record CinebenchInstallation(string ExePath, string Version, bool LooksLikeR23);

public sealed record CinebenchInstance(Process Process, IntPtr MainWindow, string ExePath, string WindowTitle);

/// <summary>
/// Finds Cinebench R23 on disk and in the process list. R23 is distributed as a portable zip
/// (Cinebench.exe in a folder such as "CinebenchR23"), so there is no registry entry to rely on;
/// we check the configured path, a running instance, and a short list of common locations.
/// </summary>
public sealed class CinebenchDetector
{
    public const string ProcessName = "Cinebench";
    private readonly LoggingService _log;

    public CinebenchDetector(LoggingService log) => _log = log;

    public CinebenchInstallation? Inspect(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return null;
        try
        {
            var vi = FileVersionInfo.GetVersionInfo(exePath);
            string version = vi.ProductVersion ?? vi.FileVersion ?? "";
            bool r23 = version.StartsWith("23", StringComparison.Ordinal)
                       || exePath.Contains("R23", StringComparison.OrdinalIgnoreCase)
                       || (vi.ProductName?.Contains("R23", StringComparison.OrdinalIgnoreCase) ?? false);
            return new CinebenchInstallation(exePath, version, r23);
        }
        catch (Exception ex)
        {
            _log.Warn($"Could not read version info of {exePath}: {ex.Message}");
            return new CinebenchInstallation(exePath, "", false);
        }
    }

    /// <summary>Search likely folders (depth-limited, so this stays fast).</summary>
    public IReadOnlyList<CinebenchInstallation> FindInstallations(string? configuredPath)
    {
        var found = new Dictionary<string, CinebenchInstallation>(StringComparer.OrdinalIgnoreCase);
        void Add(string? path)
        {
            if (path is null || found.ContainsKey(path)) return;
            var inst = Inspect(path);
            if (inst is not null) found[path] = inst;
        }

        Add(configuredPath);
        foreach (var running in FindRunning()) Add(running.ExePath);

        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Path.Combine(user, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            @"C:\Tools", @"C:\Benchmarks", @"D:\", @"D:\Tools", @"D:\Benchmarks",
        ];

        var opts = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 3,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        };

        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "Cinebench*.exe", opts)) Add(f);
            }
            catch (Exception ex)
            {
                _log.Warn($"Search of {root} failed: {ex.Message}");
            }
        }

        return found.Values.OrderByDescending(i => i.LooksLikeR23).ToList();
    }

    /// <summary>Running Cinebench processes that have a main window.</summary>
    public IReadOnlyList<CinebenchInstance> FindRunning()
    {
        var list = new List<CinebenchInstance>();
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            try
            {
                var hwnd = WindowHelper.FindMainWindow(p.Id);
                string path = "";
                try { path = p.MainModule?.FileName ?? ""; } catch { /* access denied on elevated process */ }
                list.Add(new CinebenchInstance(p, hwnd, path, hwnd == IntPtr.Zero ? "" : WindowHelper.GetTitle(hwnd)));
            }
            catch (Exception ex)
            {
                _log.Warn($"Could not inspect process {p.Id}: {ex.Message}");
                p.Dispose();
            }
        }
        return list;
    }

    /// <summary>Launch the GUI without arguments and wait for its main window.</summary>
    public async Task<CinebenchInstance> LaunchGuiAsync(string exePath, TimeSpan timeout, CancellationToken ct)
    {
        if (!File.Exists(exePath)) throw new FileNotFoundException("Cinebench executable not found.", exePath);

        _log.Info($"Launching Cinebench GUI: {exePath}");
        var p = Process.Start(new ProcessStartInfo(exePath)
        {
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
            UseShellExecute = false,
        }) ?? throw new InvalidOperationException("Process.Start returned null.");

        return await WaitForMainWindowAsync(p, exePath, timeout, ct);
    }

    public static async Task<CinebenchInstance> WaitForMainWindowAsync(Process p, string exePath, TimeSpan timeout, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var deadline = started + timeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (p.HasExited) throw new InvalidOperationException($"Cinebench exited during start-up (code {p.ExitCode}).");
            var hwnd = WindowHelper.FindMainWindow(p.Id);
            string title = hwnd == IntPtr.Zero ? "" : WindowHelper.GetTitle(hwnd);
            // Prefer the titled main window; accept any main window after 15 s (title format may differ by build).
            if (hwnd != IntPtr.Zero &&
                (title.StartsWith("CINEBENCH", StringComparison.OrdinalIgnoreCase) || DateTime.UtcNow - started > TimeSpan.FromSeconds(15)))
                return new CinebenchInstance(p, hwnd, exePath, title);
            await Task.Delay(500, ct);
        }
        throw new TimeoutException("Cinebench main window did not appear in time.");
    }
}
