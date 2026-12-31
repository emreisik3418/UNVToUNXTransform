using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Server.IISIntegration;
using Microsoft.Extensions.Options;
using UNVToUNXMigration.Web.Jobs;
using UNVToUNXMigration.Web.Support;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<WebOptions>(builder.Configuration.GetSection(WebOptions.SectionName));
var web = builder.Configuration.GetSection(WebOptions.SectionName).Get<WebOptions>() ?? new WebOptions();
web.DataDirectory = Path.GetFullPath(web.DataDirectory, builder.Environment.ContentRootPath);
builder.Services.PostConfigure<WebOptions>(o => o.DataDirectory = web.DataDirectory);

// --- Who may use the application -------------------------------------------
// In IIS: Windows authentication (anonymous disabled), and membership of one of
// the AD groups in Web:AllowedGroups. SAP BO itself is always used with the
// service account from the SapBo section; the Windows user is recorded in the
// job and in the audit log.
bool development = builder.Environment.IsDevelopment() && !string.IsNullOrWhiteSpace(web.DevelopmentUser);
if (development)
{
    builder.Services.AddAuthentication(DevelopmentAuthHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, DevelopmentAuthHandler>(DevelopmentAuthHandler.SchemeName, null);
}
else
{
    if (web.AllowedGroups.Count == 0)
    {
        throw new InvalidOperationException("Web:AllowedGroups is empty. Add the AD group(s) that may use the application, e.g. \"DOMAIN\\\\BO-Migration\".");
    }
    builder.Services.AddAuthentication(IISDefaults.AuthenticationScheme);
}

const string AllowedPolicy = "Allowed";
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AllowedPolicy, policy => policy.RequireAuthenticatedUser()
        .RequireAssertion(ctx => web.AllowedGroups.Any(g => ctx.User.IsInRole(g))));
    options.FallbackPolicy = options.GetPolicy(AllowedPolicy);
});

builder.Services.AddSingleton<EnvironmentRegistry>();
builder.Services.AddSingleton<AuditLog>();
builder.Services.AddSingleton<MappingStore>();
builder.Services.AddSingleton<FolderBrowser>();
builder.Services.AddSingleton<JobManager>();

var app = builder.Build();
app.Services.GetRequiredService<JobManager>(); // marks jobs cut off by a restart as Interrupted
var environments = app.Services.GetRequiredService<EnvironmentRegistry>(); // fails at start-up on a wrong "Environments" section

IResult UnknownEnvironment(string? name) => Results.BadRequest(new
{
    error = string.IsNullOrWhiteSpace(name) ? "Bir ortam seçin." : $"'{name}' adlı ortam tanımlı değil."
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();

static string UserOf(HttpContext ctx) => ctx.User.Identity?.Name ?? "unknown";

// Browsers send Windows credentials automatically, also for requests another
// site makes them send. A custom header cannot be added cross-site without a
// CORS preflight (which this application never allows), so requiring it on
// every change blocks such forged requests.
var api = app.MapGroup("/api");
var changes = api.MapGroup("").AddEndpointFilter(async (context, next) =>
    context.HttpContext.Request.Headers["X-UNV-Request"] == "1"
        ? await next(context)
        : Results.BadRequest(new { error = "Missing X-UNV-Request header." }));

// Reachable for every signed-in user, so the page can say who is signed in
// and whether that account has access.
api.MapGet("/me", (HttpContext ctx) =>
{
    bool allowed = web.AllowedGroups.Any(g => ctx.User.IsInRole(g));
    return Results.Ok(new
    {
        user = UserOf(ctx),
        allowed,
        rootFolderId = web.RootFolderId,
        maxUploadMegabytes = web.MaxUploadMegabytes,
        environments = environments.All.Select(e => new { name = e.Name, host = e.Host })
    });
}).RequireAuthorization(p => p.RequireAuthenticatedUser());

// --- Folders -------------------------------------------------------------------
api.MapGet("/folders", async (int? parent, string? env, FolderBrowser folders) =>
{
    var environment = environments.Find(env);
    if (environment == null)
    {
        return UnknownEnvironment(env);
    }
    try
    {
        return Results.Ok(await folders.ChildrenAsync(environment, parent ?? web.RootFolderId));
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message, statusCode: 502);
    }
});

// Many folder IDs at once (one BO session): ids=1234,6789
api.MapGet("/folders/lookup", async (string? ids, string? env, FolderBrowser folders) =>
{
    var environment = environments.Find(env);
    if (environment == null)
    {
        return UnknownEnvironment(env);
    }
    var parsed = Regex.Matches(ids ?? "", "[0-9]+").Select(m => int.TryParse(m.Value, out var i) ? i : 0).Where(i => i > 0).Distinct().ToList();
    if (parsed.Count == 0)
    {
        return Results.BadRequest(new { error = "Geçerli bir klasör ID'si bulunamadı." });
    }
    if (parsed.Count > 500)
    {
        return Results.BadRequest(new { error = "Tek seferde en fazla 500 klasör eklenebilir." });
    }
    try
    {
        return Results.Ok(await folders.LookupAsync(environment, parsed));
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message, statusCode: 502);
    }
});

api.MapGet("/folders/{id:int}", async (int id, string? env, FolderBrowser folders) =>
{
    var environment = environments.Find(env);
    if (environment == null)
    {
        return UnknownEnvironment(env);
    }
    try
    {
        var folder = await folders.FolderAsync(environment, id);
        return folder == null ? Results.NotFound(new { error = $"{id} numaralı klasör bulunamadı ya da servis hesabının görme yetkisi yok." }) : Results.Ok(folder);
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message, statusCode: 502);
    }
});

// --- Mapping file --------------------------------------------------------------
api.MapGet("/mapping", (MappingStore store) =>
{
    var current = store.Current();
    var rows = current != null && File.Exists(store.CurrentPath)
        ? store.Read(store.CurrentPath).Select(m => new { source = m.SourceUnvId, target = m.TargetUnxId }).ToList<object>()
        : new List<object>();
    return Results.Ok(new { current, rows, history = store.History() });
});

api.MapGet("/mapping/{version}/file", (string version, MappingStore store) =>
{
    var path = store.PathOf(version);
    return path == null
        ? Results.NotFound()
        : Results.File(path, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"DataSourceMapping_{version}.xlsx");
});

// One endpoint for both steps: ?activate=false only validates, ?activate=true
// validates again and, if there are no errors, makes the file the active one.
changes.MapPost("/mapping", async (HttpContext ctx, bool activate, MappingStore store, JobManager jobs, AuditLog audit) =>
{
    if (activate && jobs.Current != null)
    {
        return Results.Conflict(new { error = "Bir iş çalışırken eşleme dosyası değiştirilemez." });
    }
    if (!ctx.Request.HasFormContentType)
    {
        return Results.BadRequest(new { error = "Dosya gönderilmedi." });
    }
    var form = await ctx.Request.ReadFormAsync();
    var file = form.Files.FirstOrDefault();
    if (file == null || file.Length == 0)
    {
        return Results.BadRequest(new { error = "Dosya gönderilmedi." });
    }
    if (file.Length > web.MaxUploadMegabytes * 1024L * 1024L)
    {
        return Results.BadRequest(new { error = $"Dosya {web.MaxUploadMegabytes} MB'tan büyük olamaz." });
    }
    if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) && !file.FileName.EndsWith(".xls", StringComparison.OrdinalIgnoreCase))
    {
        return Results.BadRequest(new { error = "Yalnızca Excel dosyası (.xlsx veya .xls) yüklenebilir." });
    }

    var temp = Path.Combine(Path.GetTempPath(), $"unvmap_{Guid.NewGuid():N}{Path.GetExtension(file.FileName)}");
    try
    {
        await using (var stream = File.Create(temp))
        {
            await file.CopyToAsync(stream);
        }
        var validation = store.Validate(temp);
        if (!activate || !validation.Ok)
        {
            return Results.Ok(new { validation, activated = (MappingFileInfo?)null });
        }
        var info = store.Activate(temp, file.FileName, UserOf(ctx), validation.Rows);
        audit.Write(UserOf(ctx), "mapping.activate", new { info.Version, info.OriginalName, info.Rows, info.Sha256 });
        return Results.Ok(new { validation, activated = info });
    }
    finally
    {
        try { File.Delete(temp); } catch { /* temp file */ }
    }
});

// --- Jobs ----------------------------------------------------------------------
changes.MapPost("/jobs", async (HttpContext ctx, JobRequest request, JobManager jobs, FolderBrowser folders) =>
{
    var ids = (request.FolderIds ?? new()).Distinct().ToList();
    if (ids.Count == 0 || ids.Any(i => i <= 0))
    {
        return Results.BadRequest(new { error = "En az bir geçerli klasör ID'si seçin." });
    }

    var environment = environments.Find(request.Environment);
    if (environment == null)
    {
        return UnknownEnvironment(request.Environment);
    }

    // Every folder must exist: a wrong ID would otherwise just find 0 documents.
    List<string> names;
    try
    {
        var lookup = await folders.LookupAsync(environment, ids);
        if (lookup.Missing.Count > 0)
        {
            return Results.BadRequest(new { error = $"'{environment.Name}' ortamında bulunamayan ya da servis hesabının göremediği klasör: {string.Join(", ", lookup.Missing)}" });
        }
        names = ids.Select(i => lookup.Found.First(f => f.Id == i).Name).ToList();
    }
    catch (Exception ex)
    {
        return Results.Problem(ex.Message, statusCode: 502);
    }

    var (job, error) = jobs.TryStart(request with { FolderIds = ids }, environment, names, UserOf(ctx));
    return job == null ? Results.Conflict(new { error }) : Results.Ok(job.Record);
});

changes.MapPost("/jobs/{id}/stop", (string id, HttpContext ctx, JobManager jobs) =>
    jobs.Stop(id, UserOf(ctx)) ? Results.Ok() : Results.NotFound(new { error = "Bu iş çalışmıyor." }));

api.MapGet("/jobs", (JobManager jobs) => Results.Ok(jobs.History()));

// Live view: job, progress and the log lines after 'after'. When the job the
// browser follows ('job') has just finished, its final state is returned once
// more with running = false, so the last documents and log lines are not lost.
api.MapGet("/jobs/current", (int? after, string? job, JobManager jobs) =>
{
    var current = jobs.Current;
    var shown = current;
    if (shown == null)
    {
        var last = jobs.LastFinished;
        if (last == null || last.Record.Id != job)
        {
            return Results.Ok(new { running = false });
        }
        shown = last;
    }
    var p = shown.Progress;
    var outcomes = p.Outcomes();
    return Results.Ok(new
    {
        running = current != null,
        job = shown.Record,
        stopping = current != null && shown.Cancellation.IsCancellationRequested,
        progress = new
        {
            total = p.Total,
            started = p.Started,
            finished = p.Finished,
            phase = current != null ? p.Phase : "Finished",
            counts = p.CountsByStatus(),
            customSql = outcomes.Count(o => o.CustomSql.Contains("YES:")),
            customSqlUnknown = outcomes.Count(o => o.CustomSql.Contains("UNKNOWN:")),
            logErrors = shown.Logger.Errors,
            logWarnings = shown.Logger.Warnings
        },
        log = shown.Logger.After(after ?? 0, 1000)
    });
});

api.MapGet("/jobs/{id}", (string id, JobManager jobs) =>
{
    var record = jobs.Get(id);
    return record == null ? Results.NotFound() : Results.Ok(new { job = record, results = jobs.Results(id) });
});

api.MapGet("/jobs/{id}/{file}", (string id, string file, JobManager jobs) =>
{
    var record = jobs.Get(id);
    if (record == null)
    {
        return Results.NotFound();
    }
    var dir = jobs.JobDir(id);
    return file switch
    {
        "report" when record.ReportFile != null && Regex.IsMatch(record.ReportFile, @"^[A-Za-z]+_[0-9_]+\.csv$")
            && File.Exists(Path.Combine(dir, record.ReportFile))
            => Results.File(Path.Combine(dir, record.ReportFile), "text/csv", record.ReportFile),
        "log" when File.Exists(Path.Combine(dir, "log.txt"))
            => Results.File(Path.Combine(dir, "log.txt"), "text/plain", $"Log_{id}.txt"),
        "mapping" when File.Exists(Path.Combine(dir, "mapping.xlsx"))
            => Results.File(Path.Combine(dir, "mapping.xlsx"), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"DataSourceMapping_{id}.xlsx"),
        _ => Results.NotFound()
    };
});

api.MapGet("/audit", (AuditLog audit) => Results.Ok(audit.Last(200)));

app.Run();
