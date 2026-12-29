using System.Collections.Concurrent;

namespace UNVToUNXMigration.Services;

/// <summary>
/// Live state of a migration run, for callers that want to show progress while
/// it runs (the web front end). The console application ignores it.
/// </summary>
public class MigrationProgress
{
    private readonly ConcurrentDictionary<int, DocumentOutcome> _outcomes = new();
    private int _started;

    /// <summary>Number of documents found in the selected folders.</summary>
    public int Total { get; set; }

    /// <summary>Documents whose processing has started.</summary>
    public int Started => Volatile.Read(ref _started);

    /// <summary>Documents that have a result.</summary>
    public int Finished => _outcomes.Count;

    /// <summary>Short description of what the run is doing, e.g. "Batch 2/5".</summary>
    public string Phase { get; set; } = "Starting";

    /// <summary>Path of the CSV report, once it has been written.</summary>
    public string? ReportPath { get; set; }

    internal void MarkStarted() => Interlocked.Increment(ref _started);

    internal void Report(DocumentOutcome outcome) => _outcomes[outcome.DocumentId] = outcome;

    public IReadOnlyList<DocumentOutcome> Outcomes() => _outcomes.Values.OrderBy(o => o.DocumentName).ToList();

    public IReadOnlyDictionary<string, int> CountsByStatus() =>
        _outcomes.Values.GroupBy(o => o.Status).ToDictionary(g => g.Key, g => g.Count());
}

/// <summary>Result of one document, as shown in the reports.</summary>
public record DocumentOutcome(int DocumentId, string DocumentCuid, string DocumentName, string Status, string CustomSql, string Details);
