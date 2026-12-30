using System.Collections.Concurrent;
using System.Text.Json;
using TakeSplitter.Models;

namespace TakeSplitter.Web.Jobs;

/// <summary>Jobs live in memory and are mirrored to {DataDir}/jobs/{id}/job.json so a restart keeps history and can resume work.</summary>
public sealed class JobStore
{
    private readonly ConcurrentDictionary<string, HostedJob> _jobs = new();
    private readonly object _saveLock = new();
    public string DataDir { get; }
    public string JobsDir => Path.Combine(DataDir, "jobs");

    public JobStore(string dataDir)
    {
        DataDir = dataDir;
        Directory.CreateDirectory(JobsDir);
        foreach (var dir in Directory.EnumerateDirectories(JobsDir))
        {
            var file = Path.Combine(dir, "job.json");
            if (!File.Exists(file)) continue;
            try
            {
                var job = JsonSerializer.Deserialize<HostedJob>(File.ReadAllText(file), ProjectStore.JsonOptions);
                if (job == null) continue;
                if (job.IsActive) { job.State = JobState.Interrupted; job.Error = null; job.Message = "the server restarted while this run was busy; resuming"; job.AddLog("server restarted; the run resumes from what was already downloaded and analyzed"); }
                _jobs[job.Id] = job;
            }
            catch { /* corrupt job file: ignore */ }
        }
    }

    public string DirFor(string jobId) => Path.Combine(JobsDir, jobId);
    public string ProjectPathFor(string jobId) => Path.Combine(DirFor(jobId), "project.takes.json");
    public string OutDirFor(string jobId) => Path.Combine(DirFor(jobId), "out");

    public HostedJob Create(HostedJob job)
    {
        Directory.CreateDirectory(DirFor(job.Id));
        _jobs[job.Id] = job;
        Save(job);
        return job;
    }

    public HostedJob? Get(string id) => _jobs.TryGetValue(id, out var j) ? j : null;
    public HostedJob? GetOwned(string id, string userId) => Get(id) is { } j && j.UserId == userId ? j : null;
    public IEnumerable<HostedJob> All() => _jobs.Values.OrderByDescending(j => j.CreatedAt);
    public IEnumerable<HostedJob> ForUser(string userId) => _jobs.Values.Where(j => j.UserId == userId).OrderByDescending(j => j.CreatedAt);

    public void Save(HostedJob job)
    {
        job.UpdatedAt = DateTimeOffset.UtcNow;
        lock (_saveLock)
        {
            var path = Path.Combine(DirFor(job.Id), "job.json");
            Directory.CreateDirectory(DirFor(job.Id));
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(job, ProjectStore.JsonOptions));
            File.Move(path + ".tmp", path, true);
        }
    }

    public void Delete(string id)
    {
        _jobs.TryRemove(id, out _);
        var dir = DirFor(id);
        if (Directory.Exists(dir)) { try { Directory.Delete(dir, true); } catch { } }
    }

    public void Purge(TimeSpan olderThan)
    {
        foreach (var job in _jobs.Values.Where(j => !j.IsActive && j.UpdatedAt < DateTimeOffset.UtcNow - olderThan).ToList())
            Delete(job.Id);
    }

    public static string NewId() => Guid.NewGuid().ToString("N")[..10];
}
