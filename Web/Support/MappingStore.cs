using Microsoft.Extensions.Logging;
using ILogger = UNVToUNXMigration.Infrastructure.ILogger;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Options;
using UNVToUNXMigration.Infrastructure;
using UNVToUNXMigration.Models;
using UNVToUNXMigration.Services;

namespace UNVToUNXMigration.Web.Support;

public record MappingFileInfo(string Version, string OriginalName, string UploadedBy, DateTimeOffset UploadedAt, int Rows, string Sha256);

public record MappingValidation(bool Ok, int Rows, int UsableMappings, List<string> Errors, List<string> Warnings);

/// <summary>
/// The active DataSourceMapping file and every earlier version. A new file only
/// becomes active when it passes validation; the old one is kept in history.
/// </summary>
public class MappingStore
{
    private readonly string _dir;
    private readonly string _historyDir;
    private readonly ILoggerFactory _loggerFactory;
    private readonly object _sync = new();

    public MappingStore(IOptions<WebOptions> options, ILoggerFactory loggerFactory)
    {
        _dir = Path.Combine(options.Value.DataDirectory, "mappings");
        _historyDir = Path.Combine(_dir, "history");
        Directory.CreateDirectory(_historyDir);
        _loggerFactory = loggerFactory;
    }

    public string CurrentPath => Path.Combine(_dir, "current.xlsx");

    public MappingFileInfo? Current() => ReadInfo(Path.Combine(_dir, "current.json"));

    public List<MappingFileInfo> History() =>
        Directory.GetFiles(_historyDir, "*.json").Select(ReadInfo).Where(i => i != null).Select(i => i!)
            .OrderByDescending(i => i.UploadedAt).ToList();

    /// <summary>A version by name ("current" = the active one), or null.</summary>
    public MappingFileInfo? Find(string? version) =>
        string.IsNullOrWhiteSpace(version) || version == "current"
            ? Current()
            : History().FirstOrDefault(i => i.Version == version);

    public string? PathOf(string version)
    {
        if (version == "current")
        {
            return File.Exists(CurrentPath) ? CurrentPath : null;
        }
        if (!System.Text.RegularExpressions.Regex.IsMatch(version, "^[0-9]{8}_[0-9]{6}_[a-f0-9]{6}$"))
        {
            return null;
        }
        var path = Path.Combine(_historyDir, version + ".xlsx");
        return File.Exists(path) ? path : null;
    }

    public List<DataSourceMapping> Read(string path) => CreateReader(out _).ReadMappings(path);

    /// <summary>Checks a file with the same reader and rules the migration uses.</summary>
    public MappingValidation Validate(string path)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        List<DataSourceMapping> rows;
        try
        {
            rows = CreateReader(out _).ReadMappings(path);
        }
        catch (Exception ex)
        {
            errors.Add($"Dosya okunamadı: {ex.Message}");
            return new MappingValidation(false, 0, 0, errors, warnings);
        }

        var usable = rows.Where(r => !string.IsNullOrWhiteSpace(r.SourceUnvId)).ToList();
        if (usable.Count == 0)
        {
            errors.Add("Dosyada eşleme bulunamadı. Başlıklar 'Source UNV ID' ve 'Target UNX ID' olmalı.");
        }

        var noTarget = usable.Where(r => string.IsNullOrWhiteSpace(r.TargetUnxId)).Select(r => r.SourceUnvId).ToList();
        if (noTarget.Count > 0)
        {
            errors.Add($"{noTarget.Count} satırda Target UNX ID boş: {Sample(noTarget)}");
        }

        var conflicts = usable.Where(r => !string.IsNullOrWhiteSpace(r.TargetUnxId))
            .GroupBy(r => r.SourceUnvId.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(r => r.TargetUnxId.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .Select(g => $"{g.Key} → {string.Join(" / ", g.Select(r => r.TargetUnxId.Trim()).Distinct(StringComparer.OrdinalIgnoreCase))}")
            .ToList();
        if (conflicts.Count > 0)
        {
            errors.Add($"{conflicts.Count} kaynak UNV birden fazla farklı hedefe eşlenmiş: {Sample(conflicts)}");
        }

        var duplicates = usable.GroupBy(r => (r.SourceUnvId.Trim().ToUpperInvariant(), (r.TargetUnxId ?? "").Trim().ToUpperInvariant()))
            .Where(g => g.Count() > 1).Select(g => g.First().SourceUnvId).ToList();
        if (duplicates.Count > 0)
        {
            warnings.Add($"{duplicates.Count} satır birebir tekrar ediyor (sorun değil, bir kez kullanılır): {Sample(duplicates)}");
        }

        var same = usable.Where(r => string.Equals(r.SourceUnvId.Trim(), r.TargetUnxId?.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(r => r.SourceUnvId).ToList();
        if (same.Count > 0)
        {
            warnings.Add($"{same.Count} satırda kaynak ve hedef aynı, bu satırlar yok sayılır: {Sample(same)}");
        }

        var sources = new HashSet<string>(usable.Select(r => r.SourceUnvId.Trim()), StringComparer.OrdinalIgnoreCase);
        var chained = usable.Where(r => !string.IsNullOrWhiteSpace(r.TargetUnxId) && sources.Contains(r.TargetUnxId.Trim())
                && !string.Equals(r.SourceUnvId.Trim(), r.TargetUnxId.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(r => r.TargetUnxId).Distinct().ToList();
        if (chained.Count > 0)
        {
            warnings.Add($"{chained.Count} hedef ID aynı zamanda kaynak olarak da listelenmiş; bu hedefe dönüşen raporlar sonraki çalıştırmada yeniden eşleşir: {Sample(chained)}");
        }

        var nonNumeric = usable.Where(r => !long.TryParse(r.SourceUnvId.Trim(), out _)).Select(r => r.SourceUnvId).ToList();
        if (nonNumeric.Count > 0)
        {
            warnings.Add($"{nonNumeric.Count} kaynak ID sayı değil; raporlar kaynağı SI_ID (sayı) olarak bildirir, bu satırlar eşleşmeyebilir: {Sample(nonNumeric)}");
        }

        int usableMappings = usable.Where(r => !string.IsNullOrWhiteSpace(r.TargetUnxId)
                && !string.Equals(r.SourceUnvId.Trim(), r.TargetUnxId.Trim(), StringComparison.OrdinalIgnoreCase))
            .Select(r => r.SourceUnvId.Trim().ToUpperInvariant()).Distinct().Count();
        return new MappingValidation(errors.Count == 0, rows.Count, usableMappings, errors, warnings);
    }

    /// <summary>Makes a validated file the active one. The previous file stays in history.</summary>
    public MappingFileInfo Activate(string tempPath, string originalName, string user, int rows)
    {
        lock (_sync)
        {
            string version = $"{DateTime.Now:yyyyMMdd_HHmmss}_{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
            string sha;
            using (var stream = File.OpenRead(tempPath))
            {
                sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
            var info = new MappingFileInfo(version, Path.GetFileName(originalName), user, DateTimeOffset.Now, rows, sha);

            File.Copy(tempPath, Path.Combine(_historyDir, version + ".xlsx"));
            File.WriteAllText(Path.Combine(_historyDir, version + ".json"), JsonSerializer.Serialize(info));
            File.Copy(tempPath, CurrentPath, overwrite: true);
            File.WriteAllText(Path.Combine(_dir, "current.json"), JsonSerializer.Serialize(info));
            return info;
        }
    }

    private IExcelMappingService CreateReader(out MicrosoftLoggerAdapter logger)
    {
        logger = new MicrosoftLoggerAdapter(_loggerFactory.CreateLogger("MappingStore"));
        var services = new ServiceCollection();
        services.AddOptions();
        services.AddSingleton<ILogger>(logger);
        services.AddSingleton<IExcelMappingService, ExcelMappingService>();
        return services.BuildServiceProvider().GetRequiredService<IExcelMappingService>();
    }

    private static MappingFileInfo? ReadInfo(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<MappingFileInfo>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string Sample(List<string> items) =>
        string.Join(", ", items.Take(10)) + (items.Count > 10 ? ", ..." : "");
}
