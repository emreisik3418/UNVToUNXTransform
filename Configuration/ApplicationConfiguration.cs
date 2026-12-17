namespace UNVToUNXMigration.Configuration;

public class ApplicationConfiguration
{
    public const string SectionName = "Application";
    
    public string OutputDirectory { get; set; }
    public string MappingFileName { get; set; } = "DataSourceMapping.xlsx";

    /// <summary>
    /// When set, restricts the document scan to WebI documents under this CMS
    /// folder (SI_ID of the folder), recursively, via SI_ANCESTOR. Leave null
    /// to scan the entire repository.
    /// </summary>
    public int? SourceFolderId { get; set; }

    /// <summary>
    /// Same as SourceFolderId, for scanning several folders in one run, e.g.
    /// [ 12345, 67890 ]. Combined with SourceFolderId when both are set. Read as
    /// text because the configuration binder silently drops list items that are
    /// not valid numbers, which could leave the list empty and scan everything.
    /// </summary>
    public List<string> SourceFolderIds { get; set; } = new();

    /// <summary>
    /// Distinct folder IDs from both settings; empty means the whole repository.
    /// Throws when an ID is not a positive number.
    /// </summary>
    public List<int> GetSourceFolderIds()
    {
        var ids = new List<int>();
        if (SourceFolderId.HasValue)
        {
            ids.Add(SourceFolderId.Value);
        }
        foreach (var text in SourceFolderIds ?? new List<string>())
        {
            if (!int.TryParse(text?.Trim(), out int id))
            {
                throw new InvalidOperationException($"Application:SourceFolderIds contains an invalid folder ID: '{text}'. Only numeric SI_ID values are allowed.");
            }
            ids.Add(id);
        }
        if (ids.Any(id => id <= 0))
        {
            throw new InvalidOperationException("Application:SourceFolderId / SourceFolderIds must contain positive SI_ID values.");
        }
        return ids.Distinct().ToList();
    }

    /// <summary>
    /// When true, documents are only analysed and the matches are reported;
    /// nothing is converted or saved. Use it to check the mapping file first,
    /// and again after a migration to see which documents really moved to the
    /// UNX (AlreadyConverted) and which still use the UNV (WouldConvert).
    /// </summary>
    public bool DryRun { get; set; }

    /// <summary>
    /// When true, a real run reads every saved document again in a new session
    /// and reports those still on the UNV as NotPersisted. Off by default: a
    /// DryRun after the migration gives the same answer.
    /// </summary>
    public bool VerifyAfterSave { get; set; }
}
