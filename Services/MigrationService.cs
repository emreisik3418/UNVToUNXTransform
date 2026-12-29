using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Options;
using UNVToUNXMigration.Configuration;
using UNVToUNXMigration.Infrastructure;
using UNVToUNXMigration.Models;

namespace UNVToUNXMigration.Services;

/// <summary>
/// Runs the migration one document at a time: open -> read data providers ->
/// (if matched) convert -> save -> close. A document is never left open while
/// other documents are processed, so the number of open WebI documents on the
/// server never exceeds MaxParallelism. The previous "scan everything first,
/// convert later" flow kept every matched document open until the conversion
/// phase reached it, which on a few hundred reports exhausted the server's
/// memory after about an hour. Because a document is converted in the same
/// session it was opened in, it is also never closed and reopened in between,
/// which is what caused WSR 00400 earlier.
/// </summary>
public class MigrationService : IMigrationService
{
    private readonly IDocumentService _docService;
    private readonly IAuthenticationService _authService;
    private readonly ILogger _logger;
    private readonly SapBoConfiguration _config;
    private readonly ApplicationConfiguration _appConfig;
    private readonly MigrationProgress _progress;

    private int _closeFailures;
    private int _startedCount;
    private int _totalCount;

    // DryRun only: IDs of the target universes, to recognise converted documents.
    private HashSet<string> _targetIds = new(StringComparer.Ordinal);

    public MigrationService(IDocumentService docService, IAuthenticationService authService, ILogger logger,
        IOptions<SapBoConfiguration> config, IOptions<ApplicationConfiguration> appConfig, MigrationProgress progress)
    {
        _progress = progress;
        _docService = docService;
        _authService = authService;
        _logger = logger;
        _config = config.Value;
        _appConfig = appConfig.Value;
    }

    public async Task RunAsync(IReadOnlyList<DataSourceMapping> mappings, CancellationToken cancellationToken = default)
    {
        _progress.Phase = "Listing documents";
        var lookup = BuildLookup(mappings);
        if (lookup.Count == 0)
        {
            _logger.LogError("No usable mappings (Source UNV ID -> Target UNX ID) were loaded.");
            return;
        }

        var entries = await _docService.ListWebiDocumentsAsync();
        if (entries.Count == 0)
        {
            _logger.LogWarning("No WebI documents found.");
            return;
        }

        int batchSize = _config.BatchSize > 0 ? _config.BatchSize : 50;
        int maxParallelism = _config.MaxParallelism > 0 ? _config.MaxParallelism : 2;
        int totalBatches = (int)Math.Ceiling((double)entries.Count / batchSize);

        if (_appConfig.DryRun)
        {
            _logger.LogWarning("DRY RUN: documents will only be analysed, nothing will be changed or saved.");
            _targetIds = await ResolveTargetIdsAsync(lookup.Values.Distinct().ToList());
        }
        _logger.LogInformation($"Processing {entries.Count} documents in {totalBatches} batch(es) of {batchSize}, {maxParallelism} in parallel.");

        var results = new ConcurrentBag<DocumentResult>();
        _closeFailures = 0;
        _startedCount = 0;
        _totalCount = entries.Count;
        _progress.Total = entries.Count;
        bool stopped = false;

        for (int b = 0; b < totalBatches; b++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                stopped = true;
                break;
            }

            var batch = entries.Skip(b * batchSize).Take(batchSize).ToList();
            _progress.Phase = $"Batch {b + 1}/{totalBatches}";
            _logger.LogInformation("--------------------------------------------------");
            _logger.LogInformation($"Batch {b + 1}/{totalBatches} (documents {b * batchSize + 1} to {b * batchSize + batch.Count})");

            var batchResults = new ConcurrentBag<DocumentResult>();
            await ForEachParallelAsync(batch, maxParallelism, async entry =>
            {
                // Checked before a document is opened, never in the middle of one,
                // so a stop never leaves a document half converted.
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                _progress.MarkStarted();
                var r = await ProcessDocumentAsync(entry, lookup);
                batchResults.Add(r);
                Publish(r);
            });
            foreach (var r in batchResults)
            {
                results.Add(r);
            }

            var toVerify = batchResults.Where(r => r.Status == DocumentStatus.Unverified).ToList();

            // Between batches nothing is in flight, so this is a safe point to
            // start from a clean session - the same thing that made running the
            // migration in chunks of 100 reports work reliably.
            // Saved documents are always verified in a new session: the old one
            // could answer from its own copy instead of what is in the CMS.
            if (toVerify.Count > 0 || (_config.RefreshSessionAfterEachBatch && b < totalBatches - 1))
            {
                if (!await _authService.RefreshSessionAsync())
                {
                    _logger.LogError("Could not log on again after the batch. Stopping; re-run the tool to continue (already converted documents no longer match a UNV and are skipped).");
                    break;
                }
            }

            if (toVerify.Count > 0)
            {
                _logger.LogInformation($"Verifying {toVerify.Count} saved document(s) in a new session...");
                _progress.Phase = $"Verifying batch {b + 1}/{totalBatches}";
                await ForEachParallelAsync(toVerify, maxParallelism, async r =>
                {
                    await VerifyDocumentAsync(r);
                    Publish(r);
                });
            }
        }

        if (stopped || cancellationToken.IsCancellationRequested)
        {
            int notStarted = entries.Count - results.Count;
            _logger.LogWarning($"STOPPED by user: {notStarted} document(s) were not processed. Documents in progress were finished.");
        }

        if (_appConfig.DryRun)
        {
            _progress.Phase = "Describing sources";
            await DescribeOtherSourcesAsync(results.ToList());
            foreach (var r in results)
            {
                Publish(r);
            }
        }

        _progress.Phase = "Writing report";
        WriteSummary(results.ToList());
    }

    private void Publish(DocumentResult r) =>
        _progress.Report(new DocumentOutcome(r.DocumentId, r.DocumentCuid, r.DocumentName, r.Status.ToString(),
            DescribeCustomSql(r), r.Details ?? string.Empty));

    /// <summary>
    /// DryRun only: adds name and type of every source that is not in the Excel
    /// file to the report, and lists each such source once in the log so that
    /// missing mappings can be added.
    /// </summary>
    private async Task DescribeOtherSourcesAsync(List<DocumentResult> results)
    {
        var affected = results.Where(r => r.OtherSources.Count > 0).ToList();
        var ids = affected.SelectMany(r => r.OtherSources).Select(dp => dp.DataSourceId)
            .Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();

        var known = new Dictionary<string, CmsEntry>();
        bool lookupFailed = false;
        if (ids.Count > 0)
        {
            try
            {
                known = await _docService.GetDataSourcesByIdAsync(ids);
            }
            catch (Exception ex)
            {
                lookupFailed = true;
                _logger.LogWarning($"Names of the sources that are not in the Excel file could not be read: {ex.Message}");
            }
        }

        string Describe(string? id)
        {
            if (string.IsNullOrEmpty(id))
            {
                return "no source ID";
            }
            if (!known.TryGetValue(id, out var source))
            {
                return lookupFailed ? $"source {id}" : $"source {id}, not found in CMS";
            }
            string type = source.SiKind switch
            {
                "Universe" => "UNV",
                "DSL.Universe" => "UNX",
                null or "" => "type unknown",
                _ => source.SiKind
            };
            return $"source {id}, {type} '{source.SiName}'";
        }

        foreach (var r in affected)
        {
            string text = "NOT IN EXCEL: " + string.Join(", ", r.OtherSources.Select(dp => $"{dp.Name} [{Describe(dp.DataSourceId)}]"));
            r.Details = string.IsNullOrEmpty(r.Details) ? text : $"{r.Details}; {text}";
        }

        foreach (var id in ids)
        {
            int count = affected.Count(r => r.OtherSources.Any(dp => dp.DataSourceId == id));
            _logger.LogWarning($"NOT IN EXCEL: {Describe(id)} - used by {count} document(s).");
        }
    }

    private async Task<HashSet<string>> ResolveTargetIdsAsync(List<string> targets)
    {
        var ids = new HashSet<string>(targets, StringComparer.Ordinal);
        var cuids = targets.Where(t => !int.TryParse(t, out _)).ToList();
        if (cuids.Count == 0)
        {
            return ids;
        }
        try
        {
            var found = await _docService.GetUniverseIdsByCuidAsync(cuids);
            ids.UnionWith(found.Values);
            var missing = cuids.Where(c => !found.ContainsKey(c)).ToList();
            if (missing.Count > 0)
            {
                _logger.LogWarning($"{missing.Count} Target UNX ID(s) from the Excel file were not found in the CMS: {string.Join(", ", missing.Take(10))}{(missing.Count > 10 ? ", ..." : "")}. Documents already using them are counted as 'Other source'.");
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Target universes could not be looked up, already converted documents may be counted as 'Other source': {ex.Message}");
        }
        return ids;
    }

    private static async Task ForEachParallelAsync<T>(IEnumerable<T> items, int maxParallelism, Func<T, Task> action)
    {
        using var semaphore = new SemaphoreSlim(maxParallelism);
        var tasks = items.Select(async item =>
        {
            await semaphore.WaitAsync();
            try
            {
                await action(item);
            }
            finally
            {
                semaphore.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    /// <summary>Data providers that still have the source they had before the conversion.</summary>
    private static List<DataProvider> FindUnchanged(List<DataProvider> before, List<DataProvider> after) =>
        before.Where(old => after.Any(now => now.Id == old.Id
            && string.Equals(now.DataSourceId, old.DataSourceId, StringComparison.OrdinalIgnoreCase))).ToList();

    /// <summary>
    /// Opens a saved document again and checks that its data providers no longer
    /// use the old UNV. SAP can answer both the mapping and the save with success
    /// although the stored document still points to the UNV.
    /// </summary>
    private async Task VerifyDocumentAsync(DocumentResult result)
    {
        int docId = result.DocumentId;
        try
        {
            var current = await _docService.GetDataProvidersAsync(docId);
            if (current == null)
            {
                result.Details = "Saved, but the document could not be read again to verify it. Check it manually.";
                _logger.LogWarning($"UNVERIFIED: Document '{result.DocumentName}' (ID: {docId}) - {result.Details}");
                return;
            }

            var unchanged = FindUnchanged(result.ConvertedFrom, current);
            if (unchanged.Count > 0)
            {
                result.Status = DocumentStatus.NotPersisted;
                result.Details = $"SAP reported success, but these data providers still use the old UNV: {string.Join(", ", unchanged.Select(dp => $"{dp.Name} [{dp.Id}, source {dp.DataSourceId}]"))}. Before saving: {result.PreSaveCheck}";
                _logger.LogError($"NOT PERSISTED: Document '{result.DocumentName}' (ID: {docId}) - {result.Details}");
                return;
            }

            result.Status = DocumentStatus.Converted;
            result.Details = $"{result.ConvertedFrom.Count} data provider(s) converted and verified.";
            _logger.LogSuccess($"SUCCESS: Document {docId} ({result.DocumentName}) verified - {string.Join(", ", current.Where(dp => result.ConvertedFrom.Any(old => old.Id == dp.Id)).Select(dp => $"{dp.Name} now uses source {dp.DataSourceId}"))}.");
        }
        catch (Exception ex)
        {
            result.Details = $"Saved, but verification failed: {ex.Message}";
            _logger.LogError($"UNVERIFIED: Document '{result.DocumentName}' (ID: {docId}) - {result.Details}", ex);
        }
        finally
        {
            if (!await _docService.CloseDocumentAsync(docId))
            {
                Interlocked.Increment(ref _closeFailures);
            }
        }
    }

    private Dictionary<string, string> BuildLookup(IReadOnlyList<DataSourceMapping> mappings)
    {
        var lookup = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in mappings)
        {
            if (string.IsNullOrWhiteSpace(m.SourceUnvId))
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(m.TargetUnxId))
            {
                _logger.LogWarning($"Mapping for Source UNV '{m.SourceUnvId}' has no Target UNX ID - documents using it will be skipped.");
                continue;
            }
            if (string.Equals(m.SourceUnvId, m.TargetUnxId, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogWarning($"Mapping '{m.SourceUnvId}' has the same source and target ID - ignored, it would match again on every run.");
                continue;
            }
            if (lookup.TryGetValue(m.SourceUnvId, out var existing))
            {
                if (!string.Equals(existing, m.TargetUnxId, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogWarning($"Source UNV '{m.SourceUnvId}' is mapped more than once ('{existing}' and '{m.TargetUnxId}'). Using the first one: '{existing}'.");
                }
                continue;
            }
            lookup[m.SourceUnvId] = m.TargetUnxId;
        }
        foreach (var pair in lookup.Where(p => lookup.ContainsKey(p.Value)))
        {
            _logger.LogWarning($"Target '{pair.Value}' (of source '{pair.Key}') is also listed as a Source UNV ID - documents converted to it will match again on the next run. Check the Excel file.");
        }
        return lookup;
    }

    private async Task<DocumentResult> ProcessDocumentAsync(CmsEntry entry, IReadOnlyDictionary<string, string> lookup)
    {
        int docId = entry.GetId();
        var result = new DocumentResult { DocumentId = docId, DocumentCuid = entry.SiCuid ?? string.Empty, DocumentName = entry.SiName ?? string.Empty };
        bool hasUnsavedChanges = false;

        // Logged before the first request, so that if the run stops the last
        // such line without a follow-up names the report it stopped on.
        int number = Interlocked.Increment(ref _startedCount);
        _logger.LogInformation($"[{number}/{_totalCount}] Reading document '{result.DocumentName}' (ID: {docId})...");

        try
        {
            var dataProviders = await _docService.GetDataProvidersAsync(docId);
            if (dataProviders == null)
            {
                result.Status = DocumentStatus.Error;
                result.Details = "Data providers could not be read.";
                _logger.LogError($"SKIPPED: Document '{result.DocumentName}' (ID: {docId}) - data providers could not be read (see the API Get Error containing /documents/{docId}/ above).");
                return result;
            }

            if (_appConfig.DryRun)
            {
                await CheckCustomSqlAsync(result, dataProviders);
            }

            var matched = dataProviders
                .Where(dp => dp.DataSourceId != null && lookup.ContainsKey(dp.DataSourceId))
                .ToList();

            var converted = _appConfig.DryRun
                ? dataProviders.Where(dp => dp.DataSourceId != null && !matched.Contains(dp) && _targetIds.Contains(dp.DataSourceId)).ToList()
                : new List<DataProvider>();

            if (_appConfig.DryRun)
            {
                result.OtherSources = dataProviders.Except(matched).Except(converted).ToList();
            }

            if (matched.Count == 0 && converted.Count > 0)
            {
                result.Status = DocumentStatus.AlreadyConverted;
                result.Details = $"{converted.Count} data provider(s) on UNX: {string.Join(", ", converted.Select(dp => $"{dp.Name} [source {dp.DataSourceId}]"))}";
                return result;
            }

            if (matched.Count == 0)
            {
                result.Status = DocumentStatus.NoMatch;
                if (_appConfig.DryRun)
                {
                    result.Status = DocumentStatus.OtherSource;
                    result.Details = dataProviders.Count == 0 ? "Document has no data providers." : null;
                }
                return result;
            }

            foreach (var dp in matched)
            {
                _logger.LogInformation($"MATCH: Document '{result.DocumentName}' (ID: {docId}) DataProvider '{dp.Name}' uses Source UNV '{dp.DataSourceId}' -> Target UNX '{lookup[dp.DataSourceId]}'.");
            }

            if (_appConfig.DryRun)
            {
                result.Status = DocumentStatus.WouldConvert;
                result.Details = $"{matched.Count} data provider(s) on UNV: {string.Join(", ", matched.Select(dp => $"{dp.Name} [source {dp.DataSourceId}]"))}";
                if (converted.Count > 0)
                {
                    result.Details += $"; PARTLY CONVERTED, already on UNX: {string.Join(", ", converted.Select(dp => dp.Name))}";
                }
                return result;
            }

            var failedDpIds = new List<string>();
            foreach (var targetGroup in matched.GroupBy(dp => lookup[dp.DataSourceId]))
            {
                var dpIds = targetGroup.Select(dp => dp.Id).ToList();
                _logger.LogInformation($"Document {docId}: converting {dpIds.Count} data provider(s) to {targetGroup.Key}...");
                failedDpIds.AddRange(await _docService.ChangeDataSourceAsync(docId, dpIds, targetGroup.Key));
            }

            if (failedDpIds.Count > 0)
            {
                // Do not persist a half-converted document: the changes are discarded
                // when it is closed (state "Unused"), so the report stays on its original UNVs and can be fixed and re-run.
                hasUnsavedChanges = true; // discarded when the document is closed below
                var failedNames = matched.Where(dp => failedDpIds.Contains(dp.Id)).Select(dp => dp.Name);
                result.Status = DocumentStatus.Failed;
                result.Details = $"Not converted: {string.Join(", ", failedNames)}. Document left unchanged.";
                _logger.LogError($"FAILURE: Document {docId} ({result.DocumentName}) - {result.Details}");
                return result;
            }

            if (!_appConfig.VerifyAfterSave)
            {
                if (await _docService.SaveDocumentAsync(docId))
                {
                    result.Status = DocumentStatus.Converted;
                    result.Details = $"{matched.Count} data provider(s) converted (not verified).";
                    _logger.LogSuccess($"SUCCESS: Document {docId} ({result.DocumentName}) converted and saved.");
                }
                else
                {
                    hasUnsavedChanges = true;
                    MarkSaveFailed(result);
                }
                return result;
            }

            // Diagnosis only: shows whether a conversion that does not stick was
            // lost when the plan was applied or when the document was saved.
            var open = await _docService.GetDataProvidersAsync(docId);
            string state = await _docService.GetDocumentStateAsync(docId) ?? "unknown";
            var notApplied = open == null ? null : FindUnchanged(matched, open);
            result.PreSaveCheck = notApplied == null
                ? $"data providers unreadable, document state '{state}'"
                : notApplied.Count == 0
                    ? $"new source active in the open document, document state '{state}'"
                    : $"old source still active for {string.Join(", ", notApplied.Select(dp => dp.Name))}, document state '{state}'";
            _logger.LogInformation($"Document {docId} before saving: {result.PreSaveCheck}.");

            if (await _docService.SaveDocumentAsync(docId))
            {
                // Final status is set by VerifyDocumentAsync after the batch.
                result.Status = DocumentStatus.Unverified;
                result.Details = "Saved, not verified.";
                result.ConvertedFrom = matched;
            }
            else
            {
                hasUnsavedChanges = true;
                MarkSaveFailed(result);
            }

            return result;
        }
        catch (Exception ex)
        {
            result.Status = DocumentStatus.Error;
            result.Details = ex.Message;
            _logger.LogError($"Unexpected error on Document {docId} ({result.DocumentName}): {ex.Message}", ex);
            return result;
        }
        finally
        {
            // Always release the document, whatever happened above.
            if (!await _docService.CloseDocumentAsync(docId, hasUnsavedChanges))
            {
                Interlocked.Increment(ref _closeFailures);
            }
        }
    }

    /// <summary>
    /// DryRun only: records which data providers use a custom SQL script. Such a
    /// script is written for the old universe, so it has to be checked by hand
    /// after the change of source.
    /// </summary>
    private async Task CheckCustomSqlAsync(DocumentResult result, List<DataProvider> dataProviders)
    {
        foreach (var dp in dataProviders.Where(dp => !string.IsNullOrEmpty(dp.Id)))
        {
            bool? custom = await _docService.IsCustomSqlAsync(result.DocumentId, dp.Id);
            if (custom == true)
            {
                result.CustomSql.Add(dp.Name);
                _logger.LogWarning($"CUSTOM SQL: Document '{result.DocumentName}' (ID: {result.DocumentId}) DataProvider '{dp.Name}' [{dp.Id}] uses a custom SQL script.");
            }
            else if (custom == null)
            {
                result.CustomSqlUnknown.Add(dp.Name);
            }
        }
    }

    private static string DescribeCustomSql(DocumentResult r)
    {
        var parts = new List<string>();
        if (r.CustomSql.Count > 0)
        {
            parts.Add("YES: " + string.Join(", ", r.CustomSql));
        }
        if (r.CustomSqlUnknown.Count > 0)
        {
            parts.Add("UNKNOWN: " + string.Join(", ", r.CustomSqlUnknown));
        }
        return string.Join(" | ", parts);
    }

    private void MarkSaveFailed(DocumentResult result)
    {
        result.Status = DocumentStatus.Failed;
        result.Details = "Conversion succeeded but saving failed. Document left unchanged.";
        _logger.LogError($"FAILURE: Document {result.DocumentId} ({result.DocumentName}) - {result.Details}");
    }

    private void WriteSummary(List<DocumentResult> results)
    {
        int Count(DocumentStatus s) => results.Count(r => r.Status == s);

        _logger.LogInformation("==================================================");
        _logger.LogInformation($"Documents scanned:          {results.Count}");
        _logger.LogInformation($"{(_appConfig.DryRun ? "Other source (not in Excel):" : "No matching UNV:           ")} {Count(_appConfig.DryRun ? DocumentStatus.OtherSource : DocumentStatus.NoMatch)}");
        if (_appConfig.DryRun)
        {
            _logger.LogSuccess($"Already converted (UNX):    {Count(DocumentStatus.AlreadyConverted)}");
            _logger.LogWarning($"Still on UNV:               {Count(DocumentStatus.WouldConvert)}");
            int customDocs = results.Count(r => r.CustomSql.Count > 0);
            int unknownDocs = results.Count(r => r.CustomSqlUnknown.Count > 0);
            if (customDocs > 0)
            {
                _logger.LogWarning($"With custom SQL script:     {customDocs} document(s), {results.Sum(r => r.CustomSql.Count)} data provider(s)");
            }
            else
            {
                _logger.LogInformation("With custom SQL script:     0");
            }
            if (unknownDocs > 0)
            {
                _logger.LogWarning($"Custom SQL not determined:  {unknownDocs} document(s) (no query plan, e.g. context prompts)");
            }
        }
        else
        {
            _logger.LogSuccess($"{(_appConfig.VerifyAfterSave ? "Converted and verified:    " : "Converted and saved:       ")} {Count(DocumentStatus.Converted)}");
            if (Count(DocumentStatus.NotPersisted) > 0)
            {
                _logger.LogError($"NOT persisted (still UNV):  {Count(DocumentStatus.NotPersisted)}");
            }
            if (Count(DocumentStatus.Unverified) > 0)
            {
                _logger.LogWarning($"Saved but not verified:     {Count(DocumentStatus.Unverified)}");
            }
            _logger.LogInformation($"Failed (left unchanged):    {Count(DocumentStatus.Failed)}");
        }
        _logger.LogInformation($"Errors (could not process): {Count(DocumentStatus.Error)}");
        if (_closeFailures > 0)
        {
            _logger.LogWarning($"Documents that could not be closed: {_closeFailures} (the server releases them after its Idle Document Timeout).");
        }

        var reportRows = results.Where(r => r.Status != DocumentStatus.NoMatch).OrderBy(r => r.Status).ThenBy(r => r.DocumentName).ToList();
        if (reportRows.Count == 0)
        {
            return;
        }

        try
        {
            var dir = _appConfig.OutputDirectory ?? AppDomain.CurrentDomain.BaseDirectory;
            var path = Path.Combine(dir, $"{(_appConfig.DryRun ? "CheckReport" : "MigrationReport")}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
            var sb = new StringBuilder();
            if (_appConfig.DryRun)
            {
                sb.AppendLine("DocumentId;DocumentCuid;DocumentName;Status;CustomSql;Details");
                foreach (var r in reportRows)
                {
                    sb.AppendLine($"{r.DocumentId};{Csv(r.DocumentCuid)};{Csv(r.DocumentName)};{r.Status};{Csv(DescribeCustomSql(r))};{Csv(r.Details)}");
                }
            }
            else
            {
                sb.AppendLine("DocumentId;DocumentCuid;DocumentName;Status;Details");
                foreach (var r in reportRows)
                {
                    sb.AppendLine($"{r.DocumentId};{Csv(r.DocumentCuid)};{Csv(r.DocumentName)};{r.Status};{Csv(r.Details)}");
                }
            }
            // UTF-8 with BOM so Excel shows Turkish characters correctly.
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            _progress.ReportPath = path;
            _logger.LogInformation($"Report written to: {path}");
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"Could not write the report file: {ex.Message}");
        }
    }

    private static string Csv(string? value)
    {
        value ??= string.Empty;
        return value.IndexOfAny(new[] { ';', '"', '\n', '\r' }) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }

    private enum DocumentStatus { Converted, NotPersisted, Unverified, Failed, Error, WouldConvert, OtherSource, AlreadyConverted, NoMatch }

    private class DocumentResult
    {
        public int DocumentId { get; set; }
        public string DocumentCuid { get; set; } = string.Empty;
        public string DocumentName { get; set; } = string.Empty;
        public DocumentStatus Status { get; set; }
        public string? Details { get; set; }
        public List<DataProvider> ConvertedFrom { get; set; } = new();
        public List<DataProvider> OtherSources { get; set; } = new();
        public string PreSaveCheck { get; set; } = string.Empty;
        public List<string> CustomSql { get; set; } = new();
        public List<string> CustomSqlUnknown { get; set; } = new();
    }
}
