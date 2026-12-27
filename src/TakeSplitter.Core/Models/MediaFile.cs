namespace TakeSplitter.Models;

/// <summary>One physical file on disk (or in a remote store) that belongs to a <see cref="Source"/>.</summary>
public sealed class MediaFile
{
    public required string Path { get; set; }
    public long SizeBytes { get; set; }
    public DateTimeOffset ModifiedAt { get; set; }
    public double DurationSeconds { get; set; }
}
