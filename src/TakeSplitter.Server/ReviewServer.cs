using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TakeSplitter.Analysis;
using TakeSplitter.Export;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Pipeline;
using TakeSplitter.Sources;

namespace TakeSplitter.Server;

/// <summary>
/// The local review server: a small HTTP API over one project file plus the embedded single-page UI.
/// Runs on the machine that holds the footage; the browser only ever sees proxies and JSON.
/// </summary>
public static class ReviewServer
{
    public static async Task RunAsync(string projectPath, int port, bool openBrowser, CancellationToken ct)
    {
        var state = new ProjectState(projectPath);
        var tools = new FfmpegTools();
        var jobs = new JobRegistry();

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.ConfigureHttpJsonOptions(o =>
        {
            o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            foreach (var c in ProjectStore.JsonOptions.Converters) o.SerializerOptions.Converters.Add(c);
            o.SerializerOptions.DefaultIgnoreCondition = ProjectStore.JsonOptions.DefaultIgnoreCondition;
        });
        var app = builder.Build();

        var embedded = new EmbeddedFileProvider(Assembly.GetExecutingAssembly(), "TakeSplitter.Server.wwwroot");
        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = embedded });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = embedded });

        var api = app.MapGroup("/api");

        api.MapGet("/project", () => state.Read(p => new
        {
            path = state.Path, p.InputPath, preset = p.Preset, p.Sources, takes = p.Takes.OrderBy(t => t.SourceId).ThenBy(t => t.StartSeconds),
            presets = Preset.Names, cacheDir = state.CacheDir, hasProxies = p.Sources.ToDictionary(s => s.Id, s => s.CacheKey != null && state.Cache.HasProxy(s.CacheKey)),
        }));

        api.MapGet("/sources/{id}/proxy", (string id) =>
        {
            var source = state.Read(p => p.Sources.FirstOrDefault(s => s.Id == id));
            if (source?.CacheKey == null || !state.Cache.HasProxy(source.CacheKey)) return Results.NotFound();
            return Results.File(state.Cache.ProxyPath(source.CacheKey), "video/mp4", enableRangeProcessing: true);
        });

        api.MapGet("/sources/{id}/features", (string id, int? points) =>
        {
            var source = state.Read(p => p.Sources.FirstOrDefault(s => s.Id == id));
            if (source?.CacheKey == null || !state.Cache.HasFeatures(source.CacheKey)) return Results.NotFound();
            var track = FeatureTrack.Load(state.Cache.FeaturesPath(source.CacheKey));
            int n = Math.Clamp(points ?? 1500, 100, 6000);
            return Results.Ok(new
            {
                duration = source.DurationSeconds > 0 ? source.DurationSeconds : track.DurationSeconds,
                rms = Downsample(track.RmsDb, n, max: true),
                luma = Downsample(track.Luma, n, max: false),
                ptsGaps = track.PtsGaps,
            });
        });

        api.MapPut("/takes/{id}", (string id, TakePatch patch) => state.Mutate(p =>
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
        }));

        api.MapPost("/sources/{id}/takes", (string id, NewTake body) => state.Mutate(p =>
        {
            var source = p.Sources.FirstOrDefault(s => s.Id == id) ?? throw new KeyNotFoundException(id);
            var take = new Take { Id = NewId(), SourceId = id, StartSeconds = Math.Max(0, body.StartSeconds), EndSeconds = Math.Min(source.DurationSeconds, body.EndSeconds), Confidence = 1, Status = TakeStatus.Confirmed, Signals = new() { "manual" } };
            p.Takes.Add(take); p.RenumberTakes();
            return take;
        }));

        api.MapPost("/takes/{id}/split", (string id, double at) => state.Mutate(p =>
        {
            var take = p.Takes.FirstOrDefault(t => t.Id == id) ?? throw new KeyNotFoundException(id);
            if (at <= take.StartSeconds + 0.1 || at >= take.EndSeconds - 0.1) throw new ArgumentOutOfRangeException(nameof(at), "split point must be inside the take");
            var right = new Take { Id = NewId(), SourceId = take.SourceId, StartSeconds = at, EndSeconds = take.EndSeconds, Confidence = 1, Status = TakeStatus.Confirmed, Signals = new() { "manual" }, Scene = take.Scene };
            take.EndSeconds = at; MarkEdited(take);
            p.Takes.Add(right); p.RenumberTakes();
            return new[] { take, right };
        }));

        api.MapPost("/takes/{id}/merge-next", (string id) => state.Mutate(p =>
        {
            var take = p.Takes.FirstOrDefault(t => t.Id == id) ?? throw new KeyNotFoundException(id);
            var next = p.TakesOf(take.SourceId).FirstOrDefault(t => t.StartSeconds > take.StartSeconds) ?? throw new InvalidOperationException("no following take");
            take.EndSeconds = next.EndSeconds; take.Signals = take.Signals.Union(next.Signals).ToList(); MarkEdited(take);
            p.Takes.Remove(next); p.RenumberTakes();
            return take;
        }));

        api.MapDelete("/takes/{id}", (string id) => state.Mutate(p => { p.Takes.RemoveAll(t => t.Id == id); p.RenumberTakes(); return new { ok = true }; }));

        api.MapPost("/resegment", (ResegmentRequest req) => state.MutateProject(p =>
        {
            var preset = Preset.ByName(req.Preset ?? p.Preset.Name);
            if (req.CutThreshold is { } th) preset.CutThreshold = th;
            if (req.MinTakeSeconds is { } mt) preset.MinTakeSeconds = mt;
            if (req.MinSilenceSeconds is { } ms) preset.MinSilenceSeconds = ms;
            if (req.SilenceDbfs is { } db) preset.SilenceDbfs = db;
            Analyzer.Resegment(p, state.Path, preset, keepReviewed: !req.ReplaceReviewed);
            return new { takes = p.Takes.Count };
        }));

        api.MapPost("/export", (ExportRequest req) =>
        {
            var options = new ExportOptions
            {
                OutputDir = Path.GetFullPath(string.IsNullOrWhiteSpace(req.OutputDir) ? Path.Combine(Path.GetDirectoryName(state.Path)!, "takes") : req.OutputDir),
                Mode = string.Equals(req.Mode, "reencode", StringComparison.OrdinalIgnoreCase) ? CutMode.Reencode : CutMode.Copy,
                HandleSeconds = req.HandleSeconds ?? 2.0,
                NameTemplate = string.IsNullOrWhiteSpace(req.NameTemplate) ? NameTemplate.Default : req.NameTemplate,
                Container = string.IsNullOrWhiteSpace(req.Container) ? "mp4" : req.Container.TrimStart('.'),
                Overwrite = req.Overwrite ?? false,
                IncludeRejected = req.IncludeRejected ?? false,
            };
            var job = jobs.Start(async (report, token) =>
            {
                var snapshot = state.Read(p => JsonSerializer.Deserialize<Project>(JsonSerializer.Serialize(p, ProjectStore.JsonOptions), ProjectStore.JsonOptions)!);
                var exporter = new Exporter(tools, new LocalFolderSource());
                var results = await exporter.ExportAsync(snapshot, options, new Progress<ExportProgress>(pr => report(pr.Done, pr.Total, pr.Message)), token);
                return results.Select(r => new { file = Path.GetFileName(r.OutputPath), r.Take.Number, source = r.Source.Name, r.Error }).ToList<object>();
            });
            return Results.Ok(new { jobId = job.Id, options.OutputDir });
        });

        api.MapGet("/jobs/{id}", (string id) => jobs.Get(id) is { } job ? Results.Ok(job.Snapshot()) : Results.NotFound());
        api.MapPost("/jobs/{id}/cancel", (string id) => { jobs.Get(id)?.Cancel(); return Results.Ok(); });

        app.MapGet("/healthz", () => "ok");

        var url = $"http://127.0.0.1:{port}";
        Console.Error.WriteLine($"TakeSplitter review: {url}   (project: {projectPath})   Ctrl+C to stop");
        if (openBrowser) TryOpenBrowser(url);
        await app.RunAsync(ct);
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

    private static void TryOpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) Process.Start("open", url);
            else Process.Start("xdg-open", url);
        }
        catch { /* headless; the URL is printed */ }
    }

    public sealed record TakePatch(double? StartSeconds, double? EndSeconds, TakeStatus? Status, string? Label, string? Scene);
    public sealed record NewTake(double StartSeconds, double EndSeconds);
    public sealed record ResegmentRequest(string? Preset, double? CutThreshold, double? MinTakeSeconds, double? MinSilenceSeconds, double? SilenceDbfs, bool ReplaceReviewed = false);
    public sealed record ExportRequest(string? OutputDir, string? Mode, double? HandleSeconds, string? NameTemplate, string? Container, bool? Overwrite, bool? IncludeRejected);
}

/// <summary>Serialises access to the project and saves after every change.</summary>
internal sealed class ProjectState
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

    public IResult MutateProject<T>(Func<Project, T> f) => Mutate(f);
}

internal sealed class JobRegistry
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

internal sealed class Job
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
