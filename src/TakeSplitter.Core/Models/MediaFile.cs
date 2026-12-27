namespace TakeSplitter.Models;

/// <summary>One physical file on disk (or in a remote store) that belongs to a <see cref="Source"/>.</summary>
public sealed class MediaFile
{
    /// <summary>Local path, or for a remote source the folder path as the user sees it (used for grouping and naming).</summary>
    public required string Path { get; set; }
    /// <summary>Remote item id when the file lives in OneDrive; null for local files.</summary>
    public string? RemoteId { get; set; }
    public long SizeBytes { get; set; }
    public DateTimeOffset ModifiedAt { get; set; }
    public double DurationSeconds { get; set; }
}
