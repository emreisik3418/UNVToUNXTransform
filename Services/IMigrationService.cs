using UNVToUNXMigration.Models;

namespace UNVToUNXMigration.Services;

public interface IMigrationService
{
    /// <summary>Scans the WebI documents and converts the ones that use a mapped UNV.</summary>
    /// <summary>
    /// Scans and converts. When cancelled, no new document is started; documents
    /// already in progress are finished, verified if configured, and reported.
    /// </summary>
    Task RunAsync(IReadOnlyList<DataSourceMapping> mappings, CancellationToken cancellationToken = default);
}
