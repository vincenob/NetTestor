using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using TakeSplitter.Analysis;
using TakeSplitter.Export;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Pipeline;
using TakeSplitter.Sources;

namespace TakeSplitter.Server;

/// <summary>Everything the review API needs for one project: resolved per request so a hosted app can serve many.</summary>
public sealed record ReviewContext(ProjectState State, IFileSource Files, FfmpegTools Tools, JobRegistry Jobs, Func<ReviewApi.ExportRequest, ExportOptions> BuildExportOptions)
{
    /// <summary>Called with the finished project after an export, e.g. to record results elsewhere.</summary>
    public Action<Project, List<ExportedTake>>? OnExported { get; init; }
}

/// <summary>
/// The review endpoints and the embedded single-page UI, independent of how they are hosted.
/// </summary>
public static class ReviewApi
{
    private static readonly EmbeddedFileProvider Embedded = new(typeof(ReviewApi).Assembly, "TakeSplitter.Server.wwwroot");

    public static void ConfigureJson(JsonSerializerOptions o)
    {
        o.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        foreach (var c in ProjectStore.JsonOptions.Converters) o.Converters.Add(c);
        o.DefaultIgnoreCondition = ProjectStore.JsonOptions.DefaultIgnoreCondition;
    }

    public static CutMode ParseMode(string? mode) => string.Equals(mode, "reencode", StringComparison.OrdinalIgnoreCase) ? CutMode.Reencode : CutMode.Copy;

    /// <summary>
    /// Serves index.html, app.js and style.css under <paramref name="prefix"/> (e.g. "" or "/jobs/{jobId}/review").
    /// The page is told where its API lives through <paramref name="apiBase"/>.
    /// </summary>
    public static void MapReviewPage(IEndpointRouteBuilder app, string prefix, Func<HttpContext, string> apiBase)
    {
        var contentTypes = new FileExtensionContentTypeProvider();
        app.MapGet(prefix + "/", (HttpContext ctx) => Results.Content(RenderIndex(apiBase(ctx), ctx.Request.PathBase + ctx.Request.Path.Value!.TrimEnd('/')), "text/html; charset=utf-8"));
        app.MapGet(prefix + "/{file}", (string file) =>
        {
            var info = Embedded.GetFileInfo(file);
            if (!info.Exists || file == "index.html") return Results.NotFound();
            contentTypes.TryGetContentType(file, out var type);
            return Results.Stream(info.CreateReadStream(), type ?? "application/octet-stream");
        });
    }

    /// <param name="apiBase">Where the page's API lives, e.g. "/api" or "/api/jobs/x/review".</param>
    /// <param name="assetBase">URL prefix for app.js and style.css, "" for the root.</param>
    public static string RenderIndex(string apiBase, string assetBase = "")
    {
        using var reader = new StreamReader(Embedded.GetFileInfo("index.html").CreateReadStream(), Encoding.UTF8);
        var html = reader.ReadToEnd();
        var inject = $"<script>window.TAKESPLIT_API_BASE = {JsonSerializer.Serialize(apiBase)};</script>\n<script src=\"{assetBase}/app.js\"></script>";
        return html.Replace("<script src=\"app.js\"></script>", inject).Replace("href=\"style.css\"", $"href=\"{assetBase}/style.css\"");
    }

    public static void MapReviewApi(RouteGroupBuilder api, Func<HttpContext, ReviewContext?> resolve)
    {
        api.MapGet("/project", (HttpContext http) => With(http, resolve, c => Results.Ok(c.State.Read(p => new
        {
            path = c.State.Path, p.InputPath, preset = p.Preset, p.Sources, takes = p.Takes.OrderBy(t => t.SourceId).ThenBy(t => t.StartSeconds),
            presets = Preset.Names, cacheDir = c.State.CacheDir, hasProxies = p.Sources.ToDictionary(s => s.Id, s => s.CacheKey != null && c.State.Cache.HasProxy(s.CacheKey)),
        }))));

        api.MapGet("/sources/{id}/proxy", (HttpContext http, string id) => With(http, resolve, c =>
        {
            var source = c.State.Read(p => p.Sources.FirstOrDefault(s => s.Id == id));
            if (source?.CacheKey == null || !c.State.Cache.HasProxy(source.CacheKey)) return Results.NotFound();
            return Results.File(c.State.Cache.ProxyPath(source.CacheKey), "video/mp4", enableRangeProcessing: true);
        }));

        api.MapGet("/sources/{id}/features", (HttpContext http, string id, int? points) => With(http, resolve, c =>
        {
            var source = c.State.Read(p => p.Sources.FirstOrDefault(s => s.Id == id));
            if (source?.CacheKey == null || !c.State.Cache.HasFeatures(source.CacheKey)) return Results.NotFound();
            var track = FeatureTrack.Load(c.State.Cache.FeaturesPath(source.CacheKey));
            int n = Math.Clamp(points ?? 1500, 100, 6000);
            return Results.Ok(new
            {
                duration = source.DurationSeconds > 0 ? source.DurationSeconds : track.DurationSeconds,
                rms = Downsample(track.RmsDb, n, max: true),
                luma = Downsample(track.Luma, n, max: false),
                ptsGaps = track.PtsGaps,
            });
        }));

        api.MapPut("/takes/{id}", (HttpContext http, string id, TakePatch patch) => With(http, resolve, c => c.State.Mutate(p =>
        {
            var take = p.Takes.FirstOrDefault(t => t.Id == id) ?? throw new KeyNotFoundException(id);
            var source = p.Sources.First(s => s.Id == take.SourceId);
            if (patch.StartSeconds is { } s0) take.StartSeconds = Math.Clamp(s0, 0, source.DurationSeconds);
            if (patch.EndSeconds is { } s1) take.EndSeconds = Math.Clamp(s1, 0, source.DurationSeconds);
            if (take.EndSeconds < take.StartSeconds) (take.StartSeconds, take.EndSeconds) = (take.EndSeconds, take.StartSeconds);
            if (patch.Status is { } st) take.Status = st;
            if (patch.Label != null) take.Label = patch.Label.Length == 0 ? null : patch.Label;
            if (patch.Scene != null) take.Scene = patch.Scene.Length == 0 ? null : patch.Scene;
            if (patch.StartSeconds != null || patch.EndSeconds != null) MarkEdited(take);
            p.RenumberTakes();
            return take;
        })));

        api.MapPost("/sources/{id}/takes", (HttpContext http, string id, NewTake body) => With(http, resolve, c => c.State.Mutate(p =>
        {
            var source = p.Sources.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException(id);
            var take = new Take { Id = NewId(), SourceId = id, StartSeconds = Math.Max(0, body.StartSeconds), EndSeconds = Math.Min(source.DurationSeconds, body.EndSeconds), Confidence = 1, Status = TakeStatus.Confirmed, Signals = new() { "manual" } };
            p.Takes.Add(take); p.RenumberTakes();
            return take;
        })));

        api.MapPost("/takes/{id}/split", (HttpContext http, string id, double at) => With(http, resolve, c => c.State.Mutate(p =>
        {
            var take = p.Takes.FirstOrDefault(t => t.Id == id) ?? throw new KeyNotFoundException(id);
            if (at <= take.StartSeconds + 0.1 || at >= take.EndSeconds - 0.1) throw new ArgumentOutOfRangeException(nameof(at), "split point must be inside the take");
            var right = new Take { Id = NewId(), SourceId = take.SourceId, StartSeconds = at, EndSeconds = take.EndSeconds, Confidence = 1, Status = TakeStatus.Confirmed, Signals = new() { "manual" }, Scene = take.Scene };
            take.EndSeconds = at; MarkEdited(take);
            p.Takes.Add(right); p.RenumberTakes();
            return new[] { take, right };
        })));

        api.MapPost("/takes/{id}/merge-next", (HttpContext http, string id) => With(http, resolve, c => c.State.Mutate(p =>
        {
            var take = p.Takes.FirstOrDefault(t => t.Id == id) ?? throw new KeyNotFoundException(id);
            var next = p.TakesOf(take.SourceId).FirstOrDefault(t => t.StartSeconds > take.StartSeconds) ?? throw new InvalidOperationException("no following take");
            take.EndSeconds = next.EndSeconds; take.Signals = take.Signals.Union(next.Signals).ToList(); MarkEdited(take);
            p.Takes.Remove(next); p.RenumberTakes();
            return take;
        })));

        api.MapDelete("/takes/{id}", (HttpContext http, string id) => With(http, resolve, c => c.State.Mutate(p => { p.Takes.RemoveAll(t => t.Id == id); p.RenumberTakes(); return new { ok = true }; })));

        api.MapPost("/resegment", (HttpContext http, ResegmentRequest req) => With(http, resolve, c => c.State.Mutate(p =>
        {
            var preset = Preset.ByName(req.Preset ?? p.Preset.Name);
            if (req.CutThreshold is { } th) preset.CutThreshold = th;
            if (req.MinTakeSeconds is { } mt) preset.MinTakeSeconds = mt;
            if (req.MinSilenceSeconds is { } ms) preset.MinSilenceSeconds = ms;
            if (req.SilenceDbfs is { } db) preset.SilenceDbfs = db;
            Analyzer.Resegment(p, c.State.Path, preset, keepReviewed: !req.ReplaceReviewed);
            return new { takes = p.Takes.Count };
        })));

        api.MapPost("/export", (HttpContext http, ExportRequest req) => With(http, resolve, c =>
        {
            var options = c.BuildExportOptions(req);
            var job = c.Jobs.Start(async (report, token) =>
            {
                var snapshot = c.State.Read(p => JsonSerializer.Deserialize<Project>(JsonSerializer.Serialize(p, ProjectStore.JsonOptions), ProjectStore.JsonOptions)!);
                var exporter = new Exporter(c.Tools, c.Files);
                var results = await exporter.ExportAsync(snapshot, options, new Progress<ExportProgress>(pr => report(pr.Done, pr.Total, pr.Message)), token);
                c.OnExported?.Invoke(snapshot, results);
                return results.Select(r => new { file = Path.GetFileName(r.OutputPath), r.Take.Number, source = r.Source.Name, r.Error }).ToList<object>();
            });
            return Results.Ok(new { jobId = job.Id, options.OutputDir, destination = options.DestinationFolder ?? options.OutputDir });
        }));

        api.MapGet("/jobs/{id}", (HttpContext http, string id) => With(http, resolve, c => c.Jobs.Get(id) is { } job ? Results.Ok(job.Snapshot()) : Results.NotFound()));
        api.MapPost("/jobs/{id}/cancel", (HttpContext http, string id) => With(http, resolve, c => { c.Jobs.Get(id)?.Cancel(); return Results.Ok(); }));
    }

    private static IResult With(HttpContext http, Func<HttpContext, ReviewContext?> resolve, Func<ReviewContext, IResult> body)
    {
        var c = resolve(http);
        return c == null ? Results.NotFound(new { error = "no such project" }) : body(c);
    }

    private static void MarkEdited(Take take)
    {
        if (take.Status == TakeStatus.Proposed) take.Status = TakeStatus.Confirmed;
        take.Confidence = 1;
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..8];

    private static float[] Downsample(float[] data, int points, bool max)
    {
        if (data.Length == 0) return Array.Empty<float>();
        if (data.Length <= points) return data;
        var result = new float[points];
        for (int i = 0; i < points; i++)
        {
            int from = (int)((long)i * data.Length / points), to = (int)((long)(i + 1) * data.Length / points);
            if (to <= from) to = from + 1;
            float acc = max ? float.MinValue : 0;
            for (int j = from; j < to && j < data.Length; j++) acc = max ? Math.Max(acc, data[j]) : acc + data[j];
            result[i] = max ? acc : acc / (to - from);
        }
        return result;
    }

    public sealed record TakePatch(double? StartSeconds, double? EndSeconds, TakeStatus? Status, string? Label, string? Scene);
    public sealed record NewTake(double StartSeconds, double EndSeconds);
    public sealed record ResegmentRequest(string? Preset, double? CutThreshold, double? MinTakeSeconds, double? MinSilenceSeconds, double? SilenceDbfs, bool ReplaceReviewed = false);
    public sealed record ExportRequest(string? OutputDir, string? Mode, double? HandleSeconds, string? NameTemplate, string? Container, bool? Overwrite, bool? IncludeRejected);
}

/// <summary>Serialises access to the project and saves after every change.</summary>
public sealed class ProjectState
{
    private readonly object _lock = new();
    private Project _project;
    public string Path { get; }
    public string CacheDir { get; }
    public FeatureCache Cache { get; }

    public ProjectState(string path)
    {
        Path = path;
        _project = ProjectStore.Load(path);
        CacheDir = ProjectStore.ResolveCacheDir(_project, path);
        Cache = new FeatureCache(CacheDir);
    }

    public T Read<T>(Func<Project, T> f) { lock (_lock) return f(_project); }

    public IResult Mutate<T>(Func<Project, T> f)
    {
        try
        {
            lock (_lock)
            {
                var result = f(_project);
                ProjectStore.Save(_project, Path);
                return Results.Ok(result);
            }
        }
        catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return Results.BadRequest(new { error = ex.Message }); }
    }
}

public sealed class JobRegistry
{
    private readonly Dictionary<string, Job> _jobs = new();
    public Job Start(Func<Action<int, int, string>, CancellationToken, Task<List<object>>> work)
    {
        var job = new Job();
        lock (_jobs) _jobs[job.Id] = job;
        job.Run(work);
        return job;
    }
    public Job? Get(string id) { lock (_jobs) return _jobs.TryGetValue(id, out var j) ? j : null; }
}

public sealed class Job
{
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private int _done, _total; private string _message = "queued"; private string _state = "running"; private List<object>? _results; private string? _error;
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];

    public void Run(Func<Action<int, int, string>, CancellationToken, Task<List<object>>> work) => _ = Task.Run(async () =>
    {
        try
        {
            var results = await work((d, t, m) => { lock (_lock) { _done = d; _total = t; _message = m; } }, _cts.Token);
            lock (_lock) { _results = results; _state = "done"; _done = _total; _message = "finished"; }
        }
        catch (OperationCanceledException) { lock (_lock) { _state = "cancelled"; _message = "cancelled"; } }
        catch (Exception ex) { lock (_lock) { _state = "failed"; _error = ex.Message; _message = ex.Message; } }
    });

    public void Cancel() => _cts.Cancel();
    public object Snapshot() { lock (_lock) return new { id = Id, state = _state, done = _done, total = _total, message = _message, results = _results, error = _error }; }
}
