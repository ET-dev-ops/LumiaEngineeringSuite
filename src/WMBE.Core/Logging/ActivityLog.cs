using System.Collections.Concurrent;

namespace Wmbe.Core.Logging;

public enum LogLevel
{
    Trace,
    Debug,
    Info,
    Warn,
    Error
}

/// <summary>A single structured log entry.</summary>
public sealed record LogEntry(DateTimeOffset Timestamp, LogLevel Level, string Source, string Message)
{
    public override string ToString() =>
        $"{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level,-5}] {Source}: {Message}";
}

/// <summary>Structured logging abstraction. Every engine operation logs through this.</summary>
public interface IActivityLog
{
    event EventHandler<LogEntry>? EntryWritten;
    void Write(LogLevel level, string source, string message);
    IReadOnlyList<LogEntry> Snapshot();

    void Trace(string source, string message) => Write(LogLevel.Trace, source, message);
    void Debug(string source, string message) => Write(LogLevel.Debug, source, message);
    void Info(string source, string message) => Write(LogLevel.Info, source, message);
    void Warn(string source, string message) => Write(LogLevel.Warn, source, message);
    void Error(string source, string message) => Write(LogLevel.Error, source, message);
}

/// <summary>
/// Thread-safe in-memory activity log that also appends to a rolling log file.
/// Raises <see cref="EntryWritten"/> so the UI can render a live operation log.
/// </summary>
public sealed class ActivityLog : IActivityLog
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private readonly string? _logFilePath;
    private readonly object _fileLock = new();
    private readonly int _maxInMemory;

    public event EventHandler<LogEntry>? EntryWritten;

    public ActivityLog(string? logFilePath = null, int maxInMemory = 10_000)
    {
        _logFilePath = logFilePath;
        _maxInMemory = maxInMemory;
        if (_logFilePath is not null)
        {
            var dir = Path.GetDirectoryName(_logFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
        }
    }

    public void Write(LogLevel level, string source, string message)
    {
        var entry = new LogEntry(DateTimeOffset.Now, level, source, message);
        _entries.Enqueue(entry);
        while (_entries.Count > _maxInMemory && _entries.TryDequeue(out _)) { }

        if (_logFilePath is not null)
        {
            try
            {
                lock (_fileLock)
                    File.AppendAllText(_logFilePath, entry + Environment.NewLine);
            }
            catch
            {
                // Logging must never throw into the caller.
            }
        }

        EntryWritten?.Invoke(this, entry);
    }

    public IReadOnlyList<LogEntry> Snapshot() => _entries.ToArray();
}
