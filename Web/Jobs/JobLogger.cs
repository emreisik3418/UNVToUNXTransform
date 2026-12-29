using UNVToUNXMigration.Infrastructure;

namespace UNVToUNXMigration.Web.Jobs;

public record LogLine(int Seq, DateTimeOffset Time, string Level, string Text);

/// <summary>
/// Log of one job: written to log.txt in the job folder (same format as the
/// console log) and kept in memory so the browser can follow it live.
/// </summary>
public sealed class JobLogger : ILogger, IDisposable
{
    private const int MaxLinesInMemory = 50_000;
    private readonly List<LogLine> _lines = new();
    private readonly StreamWriter _file;
    private readonly object _sync = new();
    private int _seq;
    private int _errors;
    private int _warnings;

    /// <summary>Number of ERROR lines so far.</summary>
    public int Errors { get { lock (_sync) return _errors; } }

    /// <summary>Number of WARN lines so far.</summary>
    public int Warnings { get { lock (_sync) return _warnings; } }

    public JobLogger(string path)
    {
        _file = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    }

    public void LogInformation(string message) => Write("INFO", message);
    public void LogWarning(string message) => Write("WARN", message);
    public void LogSuccess(string message) => Write("SUCCESS", message);
    public void LogError(string message, Exception? ex = null) =>
        Write("ERROR", ex == null ? message : message + Environment.NewLine + ex);

    private void Write(string level, string text)
    {
        lock (_sync)
        {
            var line = new LogLine(++_seq, DateTimeOffset.Now, level, text);
            if (level == "ERROR") _errors++;
            if (level == "WARN") _warnings++;
            _lines.Add(line);
            if (_lines.Count > MaxLinesInMemory)
            {
                _lines.RemoveRange(0, _lines.Count - MaxLinesInMemory);
            }
            try
            {
                _file.WriteLine($"[{level}] {line.Time:yyyy-MM-dd HH:mm:ss} - {text}");
            }
            catch
            {
                // The in-memory log still has the line.
            }
        }
    }

    public List<LogLine> After(int seq, int max)
    {
        lock (_sync)
        {
            return _lines.Where(l => l.Seq > seq).Take(max).ToList();
        }
    }

    /// <summary>Closes log.txt. The lines stay readable in memory.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            _file.Dispose();
        }
    }
}
