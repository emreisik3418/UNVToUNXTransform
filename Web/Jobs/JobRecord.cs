namespace UNVToUNXMigration.Web.Jobs;

public static class JobStatus
{
    public const string Running = "Running";
    public const string Completed = "Completed";
    public const string Stopped = "Stopped";
    public const string Failed = "Failed";
    /// <summary>The web application stopped (e.g. IIS recycle) while the job ran.</summary>
    public const string Interrupted = "Interrupted";
}

/// <param name="Environment">Name of the SAP BO environment; may be empty when only one is configured.</param>
/// <param name="MappingVersion">Mapping file version to use; empty means the active one.</param>
public record JobRequest(bool DryRun, bool VerifyAfterSave, List<int> FolderIds, string? Environment = null, string? MappingVersion = null);

/// <summary>What is stored in job.json for every run.</summary>
public class JobRecord
{
    public string Id { get; set; } = "";
    public string StartedBy { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Environment { get; set; }
    public string? EnvironmentHost { get; set; }
    public bool DryRun { get; set; }
    public bool VerifyAfterSave { get; set; }
    public List<int> FolderIds { get; set; } = new();
    public List<string> FolderNames { get; set; } = new();
    public string? MappingVersion { get; set; }
    public string? MappingName { get; set; }
    public string Status { get; set; } = JobStatus.Running;
    public string? StoppedBy { get; set; }
    public string? Error { get; set; }
    public int Total { get; set; }
    public Dictionary<string, int> Counts { get; set; } = new();
    public string? ReportFile { get; set; }
    public int CustomSqlDocuments { get; set; }
    public int CustomSqlUnknownDocuments { get; set; }
    public int LogErrors { get; set; }
    public int LogWarnings { get; set; }
}
