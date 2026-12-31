using Microsoft.Extensions.Logging;
using ILogger = UNVToUNXMigration.Infrastructure.ILogger;
using System.Collections.Concurrent;
using UNVToUNXMigration.Infrastructure;
using UNVToUNXMigration.Services;

namespace UNVToUNXMigration.Web.Support;

public record FolderInfo(int Id, string Name);

public record FolderLookup(List<FolderInfo> Found, List<int> Missing);

/// <summary>
/// Reads the CMS folder tree with the service account of an environment.
/// Every call logs on and off again (no session is kept open between clicks),
/// calls are serialised and answers are cached for a few minutes, to use as
/// few BO licences as possible. Looking up many folder IDs uses one session.
/// </summary>
public class FolderBrowser
{
    private static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(10);
    private readonly ILoggerFactory _loggerFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, (DateTime At, object? Value)> _cache = new();

    public FolderBrowser(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
    }

    public async Task<List<FolderInfo>> ChildrenAsync(BoEnvironment env, int parentId)
    {
        string key = $"{env.Name}|children:{parentId}";
        if (TryCache(key, out var hit))
        {
            return (List<FolderInfo>)hit!;
        }
        var value = await WithSessionAsync(env, async docs =>
            (await docs.ListSubfoldersAsync(parentId)).Select(f => new FolderInfo(f.GetId(), f.SiName ?? "")).ToList());
        _cache[key] = (DateTime.UtcNow, value);
        return value;
    }

    public async Task<FolderInfo?> FolderAsync(BoEnvironment env, int id) =>
        (await LookupAsync(env, new[] { id })).Found.FirstOrDefault();

    /// <summary>Checks many folder IDs at once; IDs that do not exist (or cannot be seen) are returned as missing.</summary>
    public async Task<FolderLookup> LookupAsync(BoEnvironment env, IEnumerable<int> ids)
    {
        var wanted = ids.Distinct().ToList();
        var result = new Dictionary<int, FolderInfo?>();
        var toQuery = new List<int>();
        foreach (var id in wanted)
        {
            if (TryCache($"{env.Name}|folder:{id}", out var hit))
            {
                result[id] = (FolderInfo?)hit;
            }
            else
            {
                toQuery.Add(id);
            }
        }

        if (toQuery.Count > 0)
        {
            await WithSessionAsync(env, async docs =>
            {
                foreach (var id in toQuery)
                {
                    var f = await docs.GetFolderAsync(id);
                    var info = f == null ? null : new FolderInfo(f.GetId(), f.SiName ?? "");
                    result[id] = info;
                    _cache[$"{env.Name}|folder:{id}"] = (DateTime.UtcNow, info);
                }
                return true;
            });
        }

        return new FolderLookup(
            wanted.Where(i => result[i] != null).Select(i => result[i]!).ToList(),
            wanted.Where(i => result[i] == null).ToList());
    }

    private bool TryCache(string key, out object? value)
    {
        if (_cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < CacheTime)
        {
            value = hit.Value;
            return true;
        }
        value = null;
        return false;
    }

    private async Task<T> WithSessionAsync<T>(BoEnvironment env, Func<IDocumentService, Task<T>> query)
    {
        await _gate.WaitAsync();
        try
        {
            var logger = new MicrosoftLoggerAdapter(_loggerFactory.CreateLogger("FolderBrowser"));
            var services = new ServiceCollection();
            services.AddMigrationServices(env.Configuration);
            services.AddSingleton<ILogger>(logger);
            await using var provider = services.BuildServiceProvider();
            var auth = provider.GetRequiredService<IAuthenticationService>();

            if (!await auth.LogonAsync())
            {
                throw new InvalidOperationException($"SAP BO logon to '{env.Name}' with the service account failed. " + string.Join(" ", logger.Errors));
            }
            try
            {
                return await query(provider.GetRequiredService<IDocumentService>());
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
