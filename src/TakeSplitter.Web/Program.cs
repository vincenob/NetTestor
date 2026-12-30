using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Identity.Client;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.TokenCacheProviders.Distributed;
using Microsoft.Extensions.Caching.Distributed;
using TakeSplitter.Export;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Server;
using TakeSplitter.Web.Auth;
using TakeSplitter.Web.Graph;
using TakeSplitter.Web.Jobs;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

var dataDir = config["TakeSplitter:DataDir"];
if (string.IsNullOrWhiteSpace(dataDir)) dataDir = Directory.Exists("/data") ? "/data" : Path.Combine(builder.Environment.ContentRootPath, "data");
Directory.CreateDirectory(dataDir);
bool devAuth = config.GetValue<bool>("TakeSplitter:DevAuth");
bool configured = devAuth || !string.IsNullOrWhiteSpace(config["AzureAd:ClientId"]);

builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys"))).SetApplicationName("TakeSplitter");
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost | ForwardedHeaders.XForwardedFor;
    o.KnownNetworks.Clear(); o.KnownProxies.Clear();
});

if (devAuth)
{
    builder.Services.AddAuthentication(DevAuthHandler.SchemeName).AddScheme<AuthenticationSchemeOptions, DevAuthHandler>(DevAuthHandler.SchemeName, _ => { });
}
else if (configured)
{
    builder.Services.AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApp(config.GetSection("AzureAd"))
        .EnableTokenAcquisitionToCallDownstreamApi(TokenProviders.GraphScopes)
        .AddDistributedTokenCaches();
    // Tokens live on the data share, encrypted, so background runs survive a container restart.
    builder.Services.AddSingleton<IDistributedCache>(new FileDistributedCache(Path.Combine(dataDir, "tokens")));
    builder.Services.Configure<MsalDistributedTokenCacheAdapterOptions>(o => { o.Encrypt = true; o.SlidingExpiration = TimeSpan.FromDays(30); });
    builder.Services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, o =>
    {
        o.ExpireTimeSpan = TimeSpan.FromDays(14); o.SlidingExpiration = true;
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) { ctx.Response.StatusCode = 401; return Task.CompletedTask; }
            ctx.Response.Redirect(ctx.RedirectUri); return Task.CompletedTask;
        };
    });
}
else
{
    builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
}
builder.Services.AddAuthorization();
builder.Services.AddHttpClient("graph");
// Container Apps gives 30 s after SIGTERM; leave room to mark the running job as interrupted.
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(20));
builder.Services.AddSingleton(new JobStore(dataDir));
builder.Services.AddSingleton<TokenProviders>();
builder.Services.AddSingleton<JobRunner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<JobRunner>());
builder.Services.ConfigureHttpJsonOptions(o => ReviewApi.ConfigureJson(o.SerializerOptions));

var app = builder.Build();
app.UseForwardedHeaders();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
// API calls from the page must get a 401, never a redirect to the identity provider.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments("/api") && !(ctx.User.Identity?.IsAuthenticated ?? false) && !ctx.Request.Path.StartsWithSegments("/api/me"))
    { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
    if (ctx.Request.Path.StartsWithSegments("/api/me") && !(ctx.User.Identity?.IsAuthenticated ?? false) && configured)
    { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return; }
    await next();
});
app.UseAuthorization();
// A valid cookie but no token in the cache (first visit after the cache was emptied, or the refresh
// token expired): tell the page to sign in again instead of failing with a 500.
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (Exception ex) when (ctx.Request.Path.StartsWithSegments("/api") && !ctx.Response.HasStarted && IsSignInRequired(ex))
    { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; }
});

var tools = new FfmpegTools();
if (!tools.IsAvailable()) app.Logger.LogError("ffmpeg/ffprobe not found; jobs will fail until they are installed");

app.MapGet("/healthz", () => Results.Ok(new { ok = true, configured, ffmpeg = tools.IsAvailable() }));
app.MapGet("/signin", () => configured && !devAuth
    ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, new[] { OpenIdConnectDefaults.AuthenticationScheme })
    : Results.Redirect("/"));
app.MapGet("/signout", () => configured && !devAuth
    ? Results.SignOut(new AuthenticationProperties { RedirectUri = "/" }, new[] { CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme })
    : Results.Redirect("/"));

if (!configured)
{
    app.MapGet("/api/me", () => Results.StatusCode(503));
    app.Logger.LogWarning("AzureAd:ClientId is not set; serving the setup page only. See docs/azure.md");
    app.Run();
    return;
}

var store = app.Services.GetRequiredService<JobStore>();
var runner = app.Services.GetRequiredService<JobRunner>();
var reviewContexts = new ConcurrentDictionary<string, ReviewContext>();

var api = app.MapGroup("/api").RequireAuthorization();

api.MapGet("/me", (ClaimsPrincipal user) => new { id = TokenProviders.UserId(user), name = TokenProviders.UserName(user), email = user.FindFirst("preferred_username")?.Value });

api.MapGet("/drive/children", async (ClaimsPrincipal user, string? id, CancellationToken ct) =>
{
    var graph = runner.GraphFor(user);
    id = string.IsNullOrEmpty(id) ? "root" : id;
    var folder = await graph.GetItemAsync(id, ct);
    var items = await graph.ListChildrenAsync(id, ct);
    // Breadcrumbs: walk up through known paths. Graph gives the parent path as text, so resolve ids by path.
    var crumbs = new List<object> { new { id = "root", name = "" } };
    if (id != "root")
    {
        var segments = folder.Path.Trim('/').Split('/');
        var acc = "";
        for (int i = 0; i < segments.Length; i++)
        {
            acc += "/" + segments[i];
            if (i == segments.Length - 1) crumbs.Add(new { id = folder.Id, name = segments[i] });
            else
            {
                var ancestor = await graph.GetChildByNameAsync("root", acc.TrimStart('/'), ct);
                crumbs.Add(new { id = ancestor?.Id ?? "root", name = segments[i] });
            }
        }
    }
    return Results.Ok(new
    {
        id = folder.Id, path = folder.Path, crumbs,
        items = items.Where(i => i.IsFolder || i.IsVideo || LocalFolderSource_IsVideo(i.Name))
            .OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => new { i.Id, i.Name, i.IsFolder, i.ChildCount, isVideo = i.IsVideo || LocalFolderSource_IsVideo(i.Name), i.Size, i.DurationSeconds, i.Modified }),
    });
});

api.MapGet("/jobs", (ClaimsPrincipal user) =>
{
    // A visit from the owner is the moment to pick up runs that a restart left waiting for a sign-in.
    runner.ResumeFor(user);
    return store.ForUser(TokenProviders.UserId(user)).Select(Summary);
});

api.MapPost("/jobs", (ClaimsPrincipal user, NewJobRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.InputFolderId) || req.InputFolderId == "root") return Results.BadRequest(new { error = "choose a folder, not the whole drive" });
    try { Preset.ByName(req.Preset ?? "tape"); } catch (ArgumentException ex) { return Results.BadRequest(new { error = ex.Message }); }
    var job = store.Create(new HostedJob
    {
        Id = JobStore.NewId(), UserId = TokenProviders.UserId(user), UserName = TokenProviders.UserName(user),
        InputFolderId = req.InputFolderId, OutputFolderName = Sanitize(req.OutputFolderName) is { Length: > 0 } n ? n : "Takes",
        Preset = req.Preset ?? "tape", Mode = req.Mode ?? "copy", HandleSeconds = Math.Clamp(req.HandleSeconds ?? 2, 0, 30),
        NameTemplate = string.IsNullOrWhiteSpace(req.NameTemplate) ? NameTemplate.Default : req.NameTemplate!, AutoExport = req.AutoExport ?? true,
    });
    runner.Enqueue(job, user);
    return Results.Ok(Summary(job));
});

api.MapGet("/jobs/{id}", (ClaimsPrincipal user, string id) =>
{
    var job = store.GetOwned(id, TokenProviders.UserId(user));
    if (job == null) return Results.NotFound(new { error = "no such run" });
    object? takes = null;
    var projectPath = store.ProjectPathFor(id);
    if (File.Exists(projectPath))
    {
        try
        {
            var project = reviewContexts.TryGetValue(id, out var rc) ? rc.State.Read(p => p) : ProjectStore.Load(projectPath);
            var names = project.Sources.ToDictionary(s => s.Id, s => s.Name);
            takes = project.Sources.SelectMany(s => project.TakesOf(s.Id)).Select(t => new { source = names[t.SourceId], t.Number, start = t.StartSeconds, end = t.EndSeconds, t.Confidence, status = t.Status.ToString().ToLowerInvariant(), t.Signals, t.Label, t.Scene }).ToList();
        }
        catch { /* project being written */ }
    }
    return Results.Ok(new { summary = Summary(job), job.Log, job.Results, job.Error, job.OutputWebUrl, takes });
});

api.MapPost("/jobs/{id}/cancel", (ClaimsPrincipal user, string id) => store.GetOwned(id, TokenProviders.UserId(user)) is { } job ? Results.Ok(new { cancelled = runner.Cancel(job.Id) }) : Results.NotFound());

api.MapPost("/jobs/{id}/export", (ClaimsPrincipal user, string id) =>
{
    var job = store.GetOwned(id, TokenProviders.UserId(user));
    if (job == null) return Results.NotFound();
    if (job.IsActive) return Results.BadRequest(new { error = "the run is still busy" });
    if (!File.Exists(store.ProjectPathFor(id))) return Results.BadRequest(new { error = "nothing analyzed yet" });
    job.ExportOnly = true; job.AutoExport = true; job.Results.Clear();
    runner.Enqueue(job, user);
    return Results.Ok(Summary(job));
});

api.MapPost("/jobs/{id}/retry", (ClaimsPrincipal user, string id) =>
{
    var job = store.GetOwned(id, TokenProviders.UserId(user));
    if (job == null) return Results.NotFound();
    if (job.IsActive) return Results.BadRequest(new { error = "the run is still busy" });
    if (!job.CanResume) return Results.BadRequest(new { error = "nothing to retry" });
    job.ExportOnly = false; job.Results.Clear();
    runner.Enqueue(job, user);
    return Results.Ok(Summary(job));
});

api.MapDelete("/jobs/{id}", (ClaimsPrincipal user, string id) =>
{
    var job = store.GetOwned(id, TokenProviders.UserId(user));
    if (job == null) return Results.NotFound();
    if (job.IsActive) runner.Cancel(id);
    reviewContexts.TryRemove(id, out _);
    store.Delete(id);
    return Results.Ok(new { ok = true });
});

// Review page and API, one project per job. The page is the same one the local mode ships.
ReviewApi.MapReviewPage(app, "/jobs/{jobId}/review", ctx => $"/api/jobs/{ctx.Request.RouteValues["jobId"]}/review");
ReviewApi.MapReviewApi(app.MapGroup("/api/jobs/{jobId}/review").RequireAuthorization(), http =>
{
    var jobId = http.Request.RouteValues["jobId"]?.ToString() ?? "";
    var job = store.GetOwned(jobId, TokenProviders.UserId(http.User));
    if (job == null || !File.Exists(store.ProjectPathFor(jobId))) return null;
    var user = http.User;
    return reviewContexts.GetOrAdd(jobId, _ =>
    {
        var state = new ProjectState(store.ProjectPathFor(jobId));
        var source = new OneDriveSource(runner.GraphFor(user), store.DirFor(jobId), line => { job.AddLog(line); store.Save(job); });
        if (job.OutputFolderId != null) source.ExcludeFolderIds.Add(job.OutputFolderId);
        return new ReviewContext(state, source, tools, new JobRegistry(), req => new ExportOptions
        {
            OutputDir = store.OutDirFor(jobId),
            DestinationFolder = job.OutputFolderId,
            Mode = ReviewApi.ParseMode(req.Mode ?? job.Mode),
            HandleSeconds = req.HandleSeconds ?? job.HandleSeconds,
            NameTemplate = string.IsNullOrWhiteSpace(req.NameTemplate) ? job.NameTemplate : req.NameTemplate,
            Container = string.IsNullOrWhiteSpace(req.Container) ? "mp4" : req.Container.TrimStart('.'),
            Overwrite = true,
            IncludeRejected = req.IncludeRejected ?? false,
        })
        {
            OnExported = (_, results) =>
            {
                job.Results = results.Select(r => new JobResult(Path.GetFileName(r.OutputPath), r.Source.Name, r.Take.Number, r.Error)).ToList();
                job.State = JobState.Done; job.Message = $"{results.Count(r => r.Error == null)} take(s) written to {job.OutputPath}"; job.FinishedAt = DateTimeOffset.UtcNow;
                source.DeleteDownloads(); store.Save(job);
            },
        };
    });
});

app.Run();

static object Summary(HostedJob j) => new
{
    j.Id, j.InputFolderId, j.InputPath, j.OutputFolderName, j.OutputPath, j.OutputWebUrl, j.Preset, j.Mode, j.HandleSeconds, j.NameTemplate, j.AutoExport,
    j.State, j.Message, j.Progress, j.CreatedAt, j.UpdatedAt, j.FinishedAt, j.SourceCount, j.TakeCount, j.BytesDownloaded, j.BytesTotal, j.Error,
};
static bool LocalFolderSource_IsVideo(string name) => TakeSplitter.Sources.LocalFolderSource.VideoExtensions.Contains(Path.GetExtension(name));
static bool IsSignInRequired(Exception ex) => ex is MicrosoftIdentityWebChallengeUserException or MsalUiRequiredException
    || (ex.InnerException != null && IsSignInRequired(ex.InnerException));
static string Sanitize(string? s) => new string((s ?? "").Where(c => !Path.GetInvalidFileNameChars().Contains(c) && c != '/' && c != '\\').ToArray()).Trim();

sealed record NewJobRequest(string InputFolderId, string? OutputFolderName, string? Preset, string? Mode, double? HandleSeconds, string? NameTemplate, bool? AutoExport);
