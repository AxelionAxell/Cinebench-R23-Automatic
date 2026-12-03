using System.Text;

namespace CinebenchAutomation.Core.Services;

public enum LogLevel { Info, Warning, Error }

public sealed record LogEntry(DateTime Time, LogLevel Level, string Message)
{
    public override string ToString() =>
        $"{Time:yyyy-MM-dd HH:mm:ss.fff} [{Level.ToString().ToUpperInvariant()[..4]}] {Message}";
}

/// <summary>
/// Minimal thread-safe logger. Writes to session.log in the device folder once a session starts
/// (and to a fallback file in %LocalAppData% before that). Writes are rare, so a lock is enough.
/// </summary>
public sealed class LoggingService : IDisposable
{
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private string? _currentPath;

    public event Action<LogEntry>? EntryLogged;

    public string? CurrentPath => _currentPath;

    public LoggingService(string? initialPath = null)
    {
        initialPath ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "CinebenchAutomation", "app.log");
        SetLogFile(initialPath);
    }

    /// <summary>Switch to a new log file (appends; never truncates).</summary>
    public void SetLogFile(string path)
    {
        lock (_gate)
        {
            if (string.Equals(path, _currentPath, StringComparison.OrdinalIgnoreCase)) return;
            _writer?.Dispose();
            _writer = null;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(fs, new UTF8Encoding(false)) { AutoFlush = true };
                _currentPath = path;
            }
            catch (Exception)
            {
                _currentPath = null; // Logging must never take down the automation.
            }
        }
    }

    public void Info(string message) => Write(LogLevel.Info, message);
    public void Warn(string message) => Write(LogLevel.Warning, message);
    public void Error(string message, Exception? ex = null) =>
        Write(LogLevel.Error, ex is null ? message : $"{message} :: {ex.GetType().Name}: {ex.Message}");

    private void Write(LogLevel level, string message)
    {
        var entry = new LogEntry(DateTime.Now, level, message);
        lock (_gate)
        {
            try { _writer?.WriteLine(entry.ToString()); } catch (Exception) { /* ignore */ }
        }
        EntryLogged?.Invoke(entry);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _writer?.Dispose();
            _writer = null;
        }
    }
}
