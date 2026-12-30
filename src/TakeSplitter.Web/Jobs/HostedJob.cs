using System.Text.Json.Serialization;

namespace TakeSplitter.Web.Jobs;

[JsonConverter(typeof(JsonStringEnumConverter<JobState>))]
public enum JobState { Queued, Downloading, Analyzing, AwaitingReview, Exporting, Done, Failed, Cancelled, Interrupted }

public sealed record JobResult(string File, string Source, int Number, string? Error);

/// <summary>One run of the splitter over one OneDrive folder, owned by one user.</summary>
public sealed class HostedJob
{
    public required string Id { get; set; }
    public required string UserId { get; set; }
    public string? UserName { get; set; }
    public required string InputFolderId { get; set; }
    public string InputPath { get; set; } = "";
    public string OutputFolderName { get; set; } = "Takes";
    public string? OutputFolderId { get; set; }
    public string? OutputPath { get; set; }
    public string? OutputWebUrl { get; set; }
    public string Preset { get; set; } = "narrative";
    public string Mode { get; set; } = "copy";
    public double HandleSeconds { get; set; } = 2;
    public string NameTemplate { get; set; } = "{date}_{source}_T{take:00}";
    public bool AutoExport { get; set; } = true;
    /// <summary>Set when the job is re-queued to export a reviewed project.</summary>
    public bool ExportOnly { get; set; }
    /// <summary>
    /// The owner's identity claims, so the job can get OneDrive tokens from the persisted token cache
    /// after the server restarts, without the owner having to open the app.
    /// </summary>
    public Dictionary<string, string>? UserClaims { get; set; }

    public JobState State { get; set; } = JobState.Queued;
    public string Message { get; set; } = "queued";
    public double Progress { get; set; }
    public List<string> Log { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FinishedAt { get; set; }
    public int SourceCount { get; set; }
    public int TakeCount { get; set; }
    public long BytesDownloaded { get; set; }
    public long BytesTotal { get; set; }
    public List<JobResult> Results { get; set; } = new();
    public string? Error { get; set; }

    [JsonIgnore] public bool IsActive => State is JobState.Queued or JobState.Downloading or JobState.Analyzing or JobState.Exporting;
    /// <summary>Stopped by a server restart or a failure; can be picked up again from its cached downloads and features.</summary>
    [JsonIgnore] public bool CanResume => State is JobState.Interrupted or JobState.Failed or JobState.Cancelled;

    public void AddLog(string line)
    {
        Log.Add($"{DateTimeOffset.UtcNow:HH:mm:ss} {line}");
        if (Log.Count > 400) Log.RemoveRange(0, Log.Count - 400);
    }
}
