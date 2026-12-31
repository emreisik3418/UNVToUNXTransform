using Microsoft.Extensions.Logging;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using UNVToUNXMigration.Configuration;
using UNVToUNXMigration.Infrastructure;
using UNVToUNXMigration.Services;
using UNVToUNXMigration.Web.Support;
using ILogger = UNVToUNXMigration.Infrastructure.ILogger;

namespace UNVToUNXMigration.Web.Jobs;

/// <summary>
/// Runs migration jobs in the background, one at a time (BO licences and the
/// WebI server are shared, and two runs on the same folder would conflict).
/// Every job has its own folder with job.json, log.txt, the CSV report,
/// results.json and a copy of the mapping file it used.
/// </summary>
public class JobManager
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly MappingStore _mappings;
    private readonly AuditLog _audit;
    private readonly ILogger<JobManager> _log;
    private readonly string _jobsDir;
    private readonly object _sync = new();
    private RunningJob? _current;
    private RunningJob? _lastFinished;

    public JobManager(IOptions<WebOptions> options, MappingStore mappings, AuditLog audit, ILogger<JobManager> log)
    {
        _mappings = mappings;
        _audit = audit;
        _log = log;
        _jobsDir = Path.Combine(options.Value.DataDirectory, "jobs");
        Directory.CreateDirectory(_jobsDir);
        MarkInterruptedJobs();
    }

    public sealed class RunningJob
    {
        public required JobRecord Record { get; init; }
        public required JobLogger Logger { get; init; }
        public required MigrationProgress Progress { get; init; }
        public required CancellationTokenSource Cancellation { get; init; }
        public required IConfiguration Configuration { get; init; }
    }

    public RunningJob? Current
    {
        get { lock (_sync) return _current; }
    }

    /// <summary>
    /// The job that finished last, kept in memory so a browser that was
    /// following it can still fetch its final numbers and last log lines.
    /// </summary>
    public RunningJob? LastFinished
    {
        get { lock (_sync) return _lastFinished; }
    }

    public static bool IsValidId(string id) =>
        System.Text.RegularExpressions.Regex.IsMatch(id, "^[0-9]{8}_[0-9]{6}_[a-f0-9]{6}$");

    public string JobDir(string id) => Path.Combine(_jobsDir, id);

    /// <summary>Starts a job, or returns the reason it cannot start.</summary>
    public (RunningJob? Job, string? Error) TryStart(JobRequest request, BoEnvironment env, List<string> folderNames, string user)
    {
        var mapping = _mappings.Find(request.MappingVersion);
        var mappingPath = mapping == null ? null : _mappings.PathOf(string.IsNullOrWhiteSpace(request.MappingVersion) ? "current" : mapping.Version);
        if (mapping == null || mappingPath == null)
        {
            return (null, string.IsNullOrWhiteSpace(request.MappingVersion)
                ? "Etkin bir eşleme dosyası yok. Önce 'Eşleme dosyası' sekmesinden yükleyin."
                : "Seçilen eşleme dosyası sürümü bulunamadı.");
        }
        if (request.FolderIds.Count == 0)
        {
            return (null, "En az bir klasör seçin.");
        }

        lock (_sync)
        {
            if (_current != null)
            {
                return (null, $"Şu anda {_current.Record.StartedBy} kullanıcısının başlattığı bir iş çalışıyor. Bitmesini bekleyin.");
            }

            string id = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
            string dir = JobDir(id);
            Directory.CreateDirectory(dir);

            var record = new JobRecord
            {
                Id = id,
                StartedBy = user,
                StartedAt = DateTimeOffset.Now,
                Environment = env.Name,
                EnvironmentHost = env.Host,
                DryRun = request.DryRun,
                VerifyAfterSave = !request.DryRun && request.VerifyAfterSave,
                FolderIds = request.FolderIds,
                FolderNames = folderNames,
                MappingVersion = mapping.Version,
                MappingName = mapping.OriginalName
            };
            // The job keeps its own copy, so a new upload never changes a running job.
            File.Copy(mappingPath, Path.Combine(dir, "mapping.xlsx"));
            Save(record);

            var job = new RunningJob
            {
                Record = record,
                Logger = new JobLogger(Path.Combine(dir, "log.txt")),
                Progress = new MigrationProgress(),
                Cancellation = new CancellationTokenSource(),
                Configuration = env.Configuration
            };
            _current = job;
            _audit.Write(user, "job.start", new { id, environment = env.Name, request.DryRun, record.VerifyAfterSave, request.FolderIds, mapping = mapping.Version });
            _ = Task.Run(() => RunAsync(job));
            return (job, null);
        }
    }

    public bool Stop(string id, string user)
    {
        lock (_sync)
        {
            if (_current == null || _current.Record.Id != id)
            {
                return false;
            }
            if (!_current.Cancellation.IsCancellationRequested)
            {
                _current.Record.StoppedBy = user;
                _current.Cancellation.Cancel();
                _current.Logger.LogWarning($"Stop requested by {user}. Documents in progress are finished first.");
                _audit.Write(user, "job.stop", new { id });
            }
            return true;
        }
    }

    private async Task RunAsync(RunningJob job)
    {
        var record = job.Record;
        string dir = JobDir(record.Id);
        var logger = job.Logger;
        IAuthenticationService? auth = null;
        ServiceProvider? provider = null;
        try
        {
            logger.LogInformation($"Job {record.Id} started by {record.StartedBy} on environment '{record.Environment}' ({record.EnvironmentHost}): {(record.DryRun ? "DRY RUN (check only)" : "CONVERSION")}, folders {string.Join(", ", record.FolderIds)}, mapping file '{record.MappingName}' ({record.MappingVersion}).");

            var services = new ServiceCollection();
            services.AddMigrationServices(job.Configuration);
            services.AddSingleton<ILogger>(logger);
            services.AddSingleton(job.Progress);
            services.PostConfigure<ApplicationConfiguration>(o =>
            {
                o.OutputDirectory = dir;
                o.MappingFileName = "mapping.xlsx";
                o.DryRun = record.DryRun;
                o.VerifyAfterSave = record.VerifyAfterSave;
                o.SourceFolderId = null;
                o.SourceFolderIds = record.FolderIds.Select(i => i.ToString()).ToList();
            });
            provider = services.BuildServiceProvider();

            var mappings = provider.GetRequiredService<IExcelMappingService>().ReadMappings(Path.Combine(dir, "mapping.xlsx"));
            if (mappings.Count == 0)
            {
                throw new InvalidOperationException("The mapping file contains no mappings.");
            }

            auth = provider.GetRequiredService<IAuthenticationService>();
            if (!await auth.LogonAsync())
            {
                throw new InvalidOperationException("SAP BO logon with the service account failed.");
            }

            await provider.GetRequiredService<IMigrationService>().RunAsync(mappings, job.Cancellation.Token);
            record.Status = job.Cancellation.IsCancellationRequested ? JobStatus.Stopped : JobStatus.Completed;
        }
        catch (Exception ex)
        {
            record.Status = JobStatus.Failed;
            record.Error = ex.Message;
            logger.LogError("The job failed.", ex);
            _log.LogError(ex, "Job {Id} failed", record.Id);
        }
        finally
        {
            if (auth != null)
            {
                try { await auth.LogoffAsync(); } catch { /* logged by the service */ }
            }
            if (provider != null)
            {
                await provider.DisposeAsync();
            }

            record.FinishedAt = DateTimeOffset.Now;
            record.Total = job.Progress.Total;
            record.Counts = job.Progress.CountsByStatus().ToDictionary(p => p.Key, p => p.Value);
            record.ReportFile = job.Progress.ReportPath == null ? null : Path.GetFileName(job.Progress.ReportPath);
            var outcomes = job.Progress.Outcomes();
            record.CustomSqlDocuments = outcomes.Count(o => o.CustomSql.Contains("YES:"));
            record.CustomSqlUnknownDocuments = outcomes.Count(o => o.CustomSql.Contains("UNKNOWN:"));
            try
            {
                File.WriteAllText(Path.Combine(dir, "results.json"), JsonSerializer.Serialize(job.Progress.Outcomes()));
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Could not write results of job {Id}", record.Id);
            }
            logger.LogInformation($"Job {record.Id} finished: {record.Status}.");
            record.LogErrors = logger.Errors;
            record.LogWarnings = logger.Warnings;
            Save(record);
            _audit.Write(record.StartedBy, "job.end", new { id = record.Id, record.Status, record.Counts });

            lock (_sync)
            {
                _lastFinished = job;
                _current = null;
            }
            logger.Dispose();
            job.Cancellation.Dispose();
        }
    }

    public JobRecord? Get(string id)
    {
        if (!IsValidId(id))
        {
            return null;
        }
        var current = Current;
        if (current != null && current.Record.Id == id)
        {
            return current.Record;
        }
        return Load(Path.Combine(JobDir(id), "job.json"));
    }

    public List<JobRecord> History(int max = 200) =>
        Directory.GetDirectories(_jobsDir).Select(d => Path.GetFileName(d)).Where(IsValidId)
            .OrderByDescending(d => d).Take(max)
            .Select(Get).Where(r => r != null).Select(r => r!).ToList();

    public IReadOnlyList<DocumentOutcome> Results(string id)
    {
        var current = Current;
        if (current != null && current.Record.Id == id)
        {
            return current.Progress.Outcomes();
        }
        var path = Path.Combine(JobDir(id), "results.json");
        return File.Exists(path)
            ? JsonSerializer.Deserialize<List<DocumentOutcome>>(File.ReadAllText(path)) ?? new()
            : new List<DocumentOutcome>();
    }

    private void Save(JobRecord record)
    {
        var path = Path.Combine(JobDir(record.Id), "job.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(record, Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    private static JobRecord? Load(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<JobRecord>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    private void MarkInterruptedJobs()
    {
        foreach (var dir in Directory.GetDirectories(_jobsDir))
        {
            var record = Load(Path.Combine(dir, "job.json"));
            if (record?.Status == JobStatus.Running)
            {
                record.Status = JobStatus.Interrupted;
                record.Error = "The web application stopped while this job was running (e.g. IIS recycle). Run a check (dry run) on the same folders to see where it stopped.";
                Save(record);
            }
        }
    }
}
