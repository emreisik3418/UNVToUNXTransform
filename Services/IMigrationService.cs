using UNVToUNXMigration.Models;

namespace UNVToUNXMigration.Services;

public interface IMigrationService
{
    /// <summary>Scans the WebI documents and converts the ones that use a mapped UNV.</summary>
    Task RunAsync(IReadOnlyList<DataSourceMapping> mappings);
}
