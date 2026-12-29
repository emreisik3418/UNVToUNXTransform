namespace UNVToUNXMigration.Web.Support;

public class WebOptions
{
    public const string SectionName = "Web";

    /// <summary>Folder for jobs, reports, mapping files and the audit log. Must be writable by the IIS application pool.</summary>
    public string DataDirectory { get; set; } = "data";

    /// <summary>Windows AD groups (DOMAIN\Group) whose members may use the application. Required outside development.</summary>
    public List<string> AllowedGroups { get; set; } = new();

    /// <summary>Folder shown at the top of the folder tree. 23 = Public Folders.</summary>
    public int RootFolderId { get; set; } = 23;

    public int MaxUploadMegabytes { get; set; } = 10;

    /// <summary>Development only (ASPNETCORE_ENVIRONMENT=Development): user name used instead of Windows authentication.</summary>
    public string? DevelopmentUser { get; set; }
}
