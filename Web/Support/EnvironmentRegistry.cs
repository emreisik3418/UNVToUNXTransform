namespace UNVToUNXMigration.Web.Support;

/// <summary>A SAP BO system (CMS) the application can work on.</summary>
public record BoEnvironment(string Name, string Host, IConfiguration Configuration);

/// <summary>
/// The SAP BO environments from appsettings.json. Each entry of "Environments"
/// overrides the shared "SapBo" section (usually BaseUrl, UserName, Password),
/// so settings such as MaxParallelism are written once. Without an
/// "Environments" section the "SapBo" section is the only environment.
/// Passwords stay on the server: only names and host names reach the browser.
/// </summary>
public class EnvironmentRegistry
{
    public IReadOnlyList<BoEnvironment> All { get; }

    public EnvironmentRegistry(IConfiguration root)
    {
        var sections = root.GetSection("Environments").GetChildren().ToList();
        if (sections.Count == 0)
        {
            All = new[] { new BoEnvironment("Varsayılan", HostOf(root["SapBo:BaseUrl"]), root) };
            return;
        }

        var list = new List<BoEnvironment>();
        foreach (var section in sections)
        {
            var name = section["Name"]?.Trim();
            if (string.IsNullOrEmpty(name))
            {
                throw new InvalidOperationException($"Environments:{section.Key} has no Name.");
            }
            if (list.Any(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"Environment name '{name}' is used twice.");
            }

            var overrides = section.GetSection("SapBo").AsEnumerable(makePathsRelative: true)
                .Where(p => !string.IsNullOrEmpty(p.Key) && p.Value != null)
                .Select(p => new KeyValuePair<string, string?>("SapBo:" + p.Key, p.Value));
            var configuration = new ConfigurationBuilder()
                .AddConfiguration(root)
                .AddInMemoryCollection(overrides)
                .Build();
            if (string.IsNullOrWhiteSpace(configuration["SapBo:BaseUrl"]))
            {
                throw new InvalidOperationException($"Environment '{name}' has no SapBo:BaseUrl.");
            }
            list.Add(new BoEnvironment(name, HostOf(configuration["SapBo:BaseUrl"]), configuration));
        }
        All = list;
    }

    /// <summary>The environment with this name; with a single environment, also when no name is given.</summary>
    public BoEnvironment? Find(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? (All.Count == 1 ? All[0] : null)
            : All.FirstOrDefault(e => string.Equals(e.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string HostOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";
}
