using System.Text.Json;
using Microsoft.Extensions.Options;

namespace UNVToUNXMigration.Web.Support;

/// <summary>Append-only record of who did what (one JSON object per line).</summary>
public class AuditLog
{
    private readonly string _path;
    private readonly object _sync = new();

    public AuditLog(IOptions<WebOptions> options)
    {
        Directory.CreateDirectory(options.Value.DataDirectory);
        _path = Path.Combine(options.Value.DataDirectory, "audit.log");
    }

    public void Write(string user, string action, object? details = null)
    {
        var line = JsonSerializer.Serialize(new { time = DateTimeOffset.Now, user, action, details });
        lock (_sync)
        {
            File.AppendAllText(_path, line + Environment.NewLine);
        }
    }

    public IReadOnlyList<JsonElement> Last(int count)
    {
        if (!File.Exists(_path))
        {
            return Array.Empty<JsonElement>();
        }
        string[] lines;
        lock (_sync)
        {
            lines = File.ReadAllLines(_path);
        }
        return lines.Where(l => !string.IsNullOrWhiteSpace(l)).TakeLast(count).Reverse()
            .Select(l => JsonSerializer.Deserialize<JsonElement>(l)).ToList();
    }
}
