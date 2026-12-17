using UNVToUNXMigration.Models;

namespace UNVToUNXMigration.Services;

public interface IDocumentService
{
    /// <summary>
    /// Lists WebI documents via CMS query (optionally restricted to
    /// Application.SourceFolderId). Does not open any document.
    /// </summary>
    Task<List<CmsEntry>> ListWebiDocumentsAsync();

    /// <summary>
    /// Looks up the SI_ID of universes by CUID. Documents report their source as
    /// an SI_ID, while the Excel file may list targets by CUID.
    /// </summary>
    Task<Dictionary<string, string>> GetUniverseIdsByCuidAsync(IReadOnlyCollection<string> cuids);

    /// <summary>
    /// Looks up name and kind ("Universe" = UNV, "DSL.Universe" = UNX) of data
    /// sources by SI_ID. IDs that do not exist are missing from the result.
    /// </summary>
    Task<Dictionary<string, CmsEntry>> GetDataSourcesByIdAsync(IReadOnlyCollection<string> ids);

    /// <summary>
    /// Reads a document's data providers. NOTE: this opens the document in a
    /// WebI Processing Server session - the caller must call
    /// <see cref="CloseDocumentAsync"/> once it is done with the document.
    /// Returns null if the data providers could not be read.
    /// </summary>
    Task<List<DataProvider>?> GetDataProvidersAsync(int docId);

    /// <summary>
    /// Applies the mapping plan for the given data providers. Returns the IDs
    /// of the data providers that could NOT be converted (empty = all converted).
    /// </summary>
    Task<List<string>> ChangeDataSourceAsync(int docId, List<string> dataProviderIds, string targetUnxId);

    /// <summary>
    /// State of the open document as the server reports it ("Original",
    /// "Modified", ...), or null if it could not be read.
    /// </summary>
    Task<string?> GetDocumentStateAsync(int docId);

    Task<bool> SaveDocumentAsync(int docId);

    /// <summary>
    /// Releases the document's WebI Processing Server session. Must be called
    /// for every document that was opened, otherwise sessions accumulate on the
    /// server (memory growth, SAP error RWI 00239). Unsaved changes are
    /// discarded. Set <paramref name="documentHasUnsavedChanges"/> when a
    /// conversion failed part-way, so no fallback that would save is used.
    /// </summary>
    Task<bool> CloseDocumentAsync(int docId, bool documentHasUnsavedChanges = false);
}
