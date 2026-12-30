using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using TakeSplitter.Models;
using TakeSplitter.Web.Auth;
using TakeSplitter.Web.Jobs;
using Xunit;

public class ResumeTests
{
    private static string TempDir() { var d = Path.Combine(Path.GetTempPath(), "ts-resume-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(d); return d; }

    [Fact]
    public void A_run_that_was_busy_when_the_server_stopped_comes_back_as_interrupted()
    {
        var dir = TempDir();
        var store = new JobStore(dir);
        var busy = store.Create(new HostedJob { Id = "busy", UserId = "u", InputFolderId = "f", State = JobState.Analyzing, Message = "analyzing 2001", UserClaims = new() { ["oid"] = "x" } });
        var done = store.Create(new HostedJob { Id = "done", UserId = "u", InputFolderId = "f", State = JobState.Done });
        store.Save(busy); store.Save(done);

        var reloaded = new JobStore(dir);
        var j = reloaded.Get("busy")!;
        Assert.Equal(JobState.Interrupted, j.State);
        Assert.Null(j.Error);
        Assert.True(j.CanResume);
        Assert.False(j.IsActive);
        Assert.Contains(j.Log, l => l.Contains("resumes"));
        Assert.Equal("x", j.UserClaims!["oid"]);
        Assert.Equal(JobState.Done, reloaded.Get("done")!.State);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Interrupted_state_round_trips_through_json()
    {
        var job = new HostedJob { Id = "a", UserId = "u", InputFolderId = "f", State = JobState.Interrupted };
        var json = JsonSerializer.Serialize(job, ProjectStore.JsonOptions);
        Assert.Contains("\"interrupted\"", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(JobState.Interrupted, JsonSerializer.Deserialize<HostedJob>(json, ProjectStore.JsonOptions)!.State);
    }

    [Fact]
    public void File_cache_stores_reads_expires_and_removes()
    {
        var dir = TempDir();
        var cache = new FileDistributedCache(dir);
        cache.Set("msal:acct", new byte[] { 1, 2, 3 }, new DistributedCacheEntryOptions { SlidingExpiration = TimeSpan.FromDays(30) });
        Assert.Equal(new byte[] { 1, 2, 3 }, cache.Get("msal:acct"));
        Assert.Null(cache.Get("other"));

        // A second instance over the same folder sees the entry: that is what survives a restart.
        Assert.Equal(new byte[] { 1, 2, 3 }, new FileDistributedCache(dir).Get("msal:acct"));

        cache.Set("stale", new byte[] { 9 }, new DistributedCacheEntryOptions { AbsoluteExpiration = DateTimeOffset.UtcNow.AddSeconds(-5) });
        Assert.Null(cache.Get("stale"));

        cache.Remove("msal:acct");
        Assert.Null(cache.Get("msal:acct"));
        Assert.Empty(Directory.GetFiles(dir));
        Directory.Delete(dir, true);
    }
}
