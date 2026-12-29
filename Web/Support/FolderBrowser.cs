using Microsoft.Extensions.Logging;
using ILogger = UNVToUNXMigration.Infrastructure.ILogger;
using System.Collections.Concurrent;
using UNVToUNXMigration.Infrastructure;
using UNVToUNXMigration.Services;

namespace UNVToUNXMigration.Web.Support;

public record FolderInfo(int Id, string Name);

/// <summary>
/// Reads the CMS folder tree with the service account. Every call logs on and
/// off again (no session is kept open between clicks), calls are serialised and
/// answers are cached for a few minutes, to use as few BO licences as possible.
/// </summary>
public class FolderBrowser
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(10);
    private readonly IConfiguration _configuration;
    private readonly ILoggerFactory _loggerFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTime At, object Value)> _cache = new();

    public FolderBrowser(IConfiguration configuration, ILoggerFactory loggerFactory)
    {
        _configuration = configuration;
        _loggerFactory = loggerFactory;
    }

    public Task<List<FolderInfo>> ChildrenAsync(int parentId) =>
        CachedAsync($"children:{parentId}", async docs =>
            (await docs.ListSubfoldersAsync(parentId)).Select(f => new FolderInfo(f.GetId(), f.SiName ?? "")).ToList());

    public Task<FolderInfo?> FolderAsync(int id) =>
        CachedAsync($"folder:{id}", async docs =>
        {
            var f = await docs.GetFolderAsync(id);
            return f == null ? null : new FolderInfo(f.GetId(), f.SiName ?? "");
        });

    private async Task<T> CachedAsync<T>(string key, Func<IDocumentService, Task<T>> query)
    {
        if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < CacheTime)
        {
            return (T)hit.Value;
        }

        await _gate.WaitAsync();
        try
        {
            if (_cache.TryGetValue(key, out hit) && DateTime.UtcNow - hit.At < CacheTime)
            {
                return (T)hit.Value;
            }

            var logger = new MicrosoftLoggerAdapter(_loggerFactory.CreateLogger("FolderBrowser"));
            var services = new ServiceCollection();
            services.AddMigrationServices(_configuration);
            services.AddSingleton<ILogger>(logger);
            await using var provider = services.BuildServiceProvider();
            var auth = provider.GetRequiredService<IAuthenticationService>();

            if (!await auth.LogonAsync())
            {
                throw new InvalidOperationException("SAP BO logon with the service account failed. " + string.Join(" ", logger.Errors));
            }
            try
            {
                var value = await query(provider.GetRequiredService<IDocumentService>());
                _cache[key] = (DateTime.UtcNow, value!);
                return value;
            }
            finally
            {
                await auth.LogoffAsync();
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
