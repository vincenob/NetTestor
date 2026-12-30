using System.Collections.Concurrent;
using System.Security.Claims;
using System.Threading.Channels;
using TakeSplitter.Export;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Pipeline;
using TakeSplitter.Web.Graph;
using Microsoft.Identity.Client;
using Microsoft.Identity.Web;

namespace TakeSplitter.Web.Jobs;

/// <summary>Runs jobs one at a time in the background: download, analyze, export, upload.</summary>
public sealed class JobRunner : BackgroundService
{
    private sealed record Work(HostedJob Job, ClaimsPrincipal User);
    private readonly Channel<Work> _queue = Channel.CreateUnbounded<Work>();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();
    private readonly JobStore _store;
    private readonly TokenProviders _tokens;
    private readonly IHttpClientFactory _httpFactory;
    private readonly IConfiguration _config;
    private readonly ILogger<JobRunner> _log;
    private readonly FfmpegTools _tools = new();

    public JobRunner(JobStore store, TokenProviders tokens, IHttpClientFactory httpFactory, IConfiguration config, ILogger<JobRunner> log)
    {
        _store = store; _tokens = tokens; _httpFactory = httpFactory; _config = config; _log = log;
    }

    public GraphClient GraphFor(ClaimsPrincipal user) => new(_httpFactory.CreateClient("graph"), _tokens.For(user), _config["TakeSplitter:GraphBaseUrl"]);

    public void Enqueue(HostedJob job, ClaimsPrincipal user)
    {
        job.State = JobState.Queued; job.Message = "queued"; job.Error = null; job.FinishedAt = null;
        if (user.Identity?.AuthenticationType != ResumedAuthType) job.UserClaims = user.Claims.Where(c => c.Value.Length < 512).GroupBy(c => c.Type).ToDictionary(g => g.Key, g => g.First().Value);
        _store.Save(job);
        _queue.Writer.TryWrite(new Work(job, user));
    }

    private const string ResumedAuthType = "resumed";

    /// <summary>Queues the runs of this user that a restart or a failure stopped, with their live sign-in.</summary>
    public int ResumeFor(ClaimsPrincipal user, bool includeFailed = false)
    {
        int n = 0;
        foreach (var job in _store.ForUser(TokenProviders.UserId(user)).Where(j => j.State == JobState.Interrupted || (includeFailed && j.CanResume)).ToList())
        {
            job.ExportOnly = job.ExportOnly && File.Exists(_store.ProjectPathFor(job.Id));
            Enqueue(job, user); n++;
        }
        return n;
    }

    /// <summary>After a restart: queue every interrupted run with an identity rebuilt from its saved claims. Tokens come from the persisted cache.</summary>
    private void ResumeInterrupted()
    {
        foreach (var job in _store.All().Where(j => j.State == JobState.Interrupted && j.UserClaims is { Count: > 0 }).ToList())
        {
            var identity = new ClaimsIdentity(job.UserClaims!.Select(kv => new Claim(kv.Key, kv.Value)), ResumedAuthType, "name", "roles");
            job.ExportOnly = job.ExportOnly && File.Exists(_store.ProjectPathFor(job.Id));
            Enqueue(job, new ClaimsPrincipal(identity));
        }
    }

    public bool Cancel(string jobId)
    {
        if (_running.TryGetValue(jobId, out var cts)) { cts.Cancel(); return true; }
        var job = _store.Get(jobId);
        if (job is { State: JobState.Queued }) { job.State = JobState.Cancelled; job.Message = "cancelled"; job.FinishedAt = DateTimeOffset.UtcNow; _store.Save(job); return true; }
        return false;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var retention = TimeSpan.FromDays(_config.GetValue("TakeSplitter:RetentionDays", 7));
        ResumeInterrupted();
        await foreach (var work in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            if (work.Job.State != JobState.Queued) continue;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _running[work.Job.Id] = cts;
            try { await RunAsync(work.Job, work.User, cts.Token); }
            catch (Exception) when (stoppingToken.IsCancellationRequested)
            {
                // The host is shutting down (a platform restart, a new version): keep the run resumable.
                work.Job.State = JobState.Interrupted; work.Job.Message = "the server is restarting; the run resumes afterwards"; work.Job.AddLog("interrupted by a server restart"); _store.Save(work.Job);
            }
            catch (OperationCanceledException)
            {
                work.Job.State = JobState.Cancelled; work.Job.Message = "cancelled"; work.Job.FinishedAt = DateTimeOffset.UtcNow; _store.Save(work.Job);
            }
            catch (Exception ex) when (ex is MicrosoftIdentityWebChallengeUserException or MsalUiRequiredException)
            {
                // No usable token in the cache (the owner never signed in since the cache was created, or it expired).
                _log.LogWarning(ex, "job {Job} needs the owner to sign in", work.Job.Id);
                work.Job.State = JobState.Interrupted; work.Job.Message = "waiting for you to open the app and sign in; the run then resumes"; work.Job.AddLog("needs a fresh sign-in to reach OneDrive"); _store.Save(work.Job);
            }
            catch (Exception ex)
            {
                if (await ShuttingDownAsync(stoppingToken))
                {
                    // ffmpeg dies from the platform's SIGTERM a moment before our own cancellation arrives.
                    _log.LogInformation(ex, "job {Job} interrupted by shutdown", work.Job.Id);
                    work.Job.State = JobState.Interrupted; work.Job.Message = "the server is restarting; the run resumes afterwards"; work.Job.AddLog("interrupted by a server restart"); _store.Save(work.Job);
                    continue;
                }
                _log.LogError(ex, "job {Job} failed", work.Job.Id);
                work.Job.State = JobState.Failed; work.Job.Error = ex.Message; work.Job.Message = ex.Message; work.Job.AddLog("error: " + ex.Message); work.Job.FinishedAt = DateTimeOffset.UtcNow; _store.Save(work.Job);
            }
            finally { _running.TryRemove(work.Job.Id, out _); }
            try { _store.Purge(retention); } catch { }
        }
    }

    /// <summary>Gives a shutdown that may be under way two seconds to announce itself.</summary>
    private static async Task<bool> ShuttingDownAsync(CancellationToken stoppingToken)
    {
        if (stoppingToken.IsCancellationRequested) return true;
        try { await Task.Delay(2000, stoppingToken); } catch (OperationCanceledException) { return true; }
        return stoppingToken.IsCancellationRequested;
    }

    private async Task RunAsync(HostedJob job, ClaimsPrincipal user, CancellationToken ct)
    {
        var graph = GraphFor(user);
        var dir = _store.DirFor(job.Id);
        Directory.CreateDirectory(dir);
        var source = new OneDriveSource(graph, dir, line => { job.AddLog(line); _store.Save(job); });
        var projectPath = _store.ProjectPathFor(job.Id);

        void Set(JobState state, string message, double? progress = null)
        {
            job.State = state; job.Message = message; if (progress != null) job.Progress = progress.Value;
            _store.Save(job);
        }

        // Output folder (created up front so a failed job still shows where it would have written).
        var input = await graph.GetItemAsync(job.InputFolderId, ct);
        job.InputPath = input.Path;
        var outputParentId = input.IsFolder ? input.Id : (await graph.GetChildByNameAsync("root", input.ParentPath.Trim('/'), ct))?.Id ?? "root";
        var output = await graph.EnsureFolderAsync(outputParentId, job.OutputFolderName, ct);
        job.OutputFolderId = output.Id; job.OutputPath = output.Path; job.OutputWebUrl = output.WebUrl;
        source.ExcludeFolderIds.Add(output.Id);
        _store.Save(job);

        if (!job.ExportOnly)
        {
            Set(JobState.Downloading, "listing footage", 0);
            var files = await source.ListAsync(job.InputFolderId, ct);
            if (files.Count == 0) throw new InvalidOperationException($"No video files found under {input.Path}");
            job.BytesTotal = files.Sum(f => f.SizeBytes); job.BytesDownloaded = 0;
            job.AddLog($"{files.Count} video file(s), {job.BytesTotal / 1048576.0:0} MB");
            long doneBytes = 0; long currentFile = 0;
            source.DownloadProgress = (b, total) =>
            {
                currentFile = b;
                job.BytesDownloaded = doneBytes + b;
                job.Progress = job.BytesTotal > 0 ? Math.Min(1, job.BytesDownloaded / (double)job.BytesTotal) : 0;
                job.Message = $"downloading {job.BytesDownloaded / 1048576.0:0} / {job.BytesTotal / 1048576.0:0} MB";
            };
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                await source.GetReadablePathAsync(f, ct);
                doneBytes += f.SizeBytes; currentFile = 0; job.BytesDownloaded = doneBytes; _store.Save(job);
            }

            Set(JobState.Analyzing, "analyzing", 0);
            var preset = Preset.ByName(job.Preset);
            var progress = new Progress<AnalysisProgress>(p =>
            {
                if (p.Stage is "warning") job.AddLog("warning: " + p.Message);
                if (p.Stage is "source-done") { job.AddLog($"{p.SourceName}: {p.Message}"); job.Progress = p.Fraction ?? job.Progress; }
                job.Message = p.Stage + (p.SourceName != null ? " " + p.SourceName : "") + (p.Fraction is { } f && p.Stage == "features" ? $" {f * 100:0}%" : "");
                _store.Save(job);
            });
            var analyzer = new Analyzer(_tools, source);
            var project = await analyzer.AnalyzeAsync(job.InputFolderId, preset, projectPath, new AnalyzerOptions { BuildProxy = true }, progress, ct);
            job.SourceCount = project.Sources.Count; job.TakeCount = project.Takes.Count;
            job.AddLog($"{project.Sources.Count} recording(s), {project.Takes.Count} take(s)");
            if (!job.AutoExport)
            {
                source.DeleteDownloads();
                job.FinishedAt = DateTimeOffset.UtcNow;
                Set(JobState.AwaitingReview, "ready for review", 1);
                return;
            }
        }

        Set(JobState.Exporting, "exporting", 0);
        var loaded = ProjectStore.Load(projectPath);
        loaded.InputPath = job.InputFolderId;
        var options = new ExportOptions
        {
            OutputDir = _store.OutDirFor(job.Id),
            DestinationFolder = job.OutputFolderId,
            Mode = string.Equals(job.Mode, "reencode", StringComparison.OrdinalIgnoreCase) ? CutMode.Reencode : CutMode.Copy,
            HandleSeconds = job.HandleSeconds,
            NameTemplate = string.IsNullOrWhiteSpace(job.NameTemplate) ? NameTemplate.Default : job.NameTemplate,
            Overwrite = true,
        };
        var exporter = new Exporter(_tools, source);
        var results = await exporter.ExportAsync(loaded, options, new Progress<ExportProgress>(p =>
        {
            job.Progress = p.Total > 0 ? p.Done / (double)p.Total : 0; job.Message = p.Message; _store.Save(job);
        }), ct);
        job.Results = results.Select(r => new JobResult(Path.GetFileName(r.OutputPath), r.Source.Name, r.Take.Number, r.Error)).ToList();
        job.TakeCount = loaded.Takes.Count;
        foreach (var r in results.Where(r => r.Error != null)) job.AddLog($"{Path.GetFileName(r.OutputPath)}: {r.Error}");
        source.DeleteDownloads();
        job.FinishedAt = DateTimeOffset.UtcNow;
        int ok = results.Count(r => r.Error == null);
        Set(JobState.Done, $"{ok} take(s) written to {job.OutputPath}", 1);
    }
}
