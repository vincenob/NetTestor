namespace TakeSplitter.Models;

/// <summary>
/// One logical recording: a single file, or several spanned files the camera wrote back to back
/// because of the card's file-size limit. Takes are always expressed on the source's continuous timeline.
/// </summary>
public sealed class Source
{
    public required string Id { get; set; }
    public required string Name { get; set; }
    public List<MediaFile> Files { get; set; } = new();
    public double DurationSeconds { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double FrameRate { get; set; }
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
    public int AudioChannels { get; set; }
    public bool Interlaced { get; set; }
    public string? StartTimecode { get; set; }
    public DateTimeOffset? RecordedAt { get; set; }
    /// <summary>Key of the cached feature/proxy set, derived from the files' path, size and mtime.</summary>
    public string? CacheKey { get; set; }
    public bool IsSpanned => Files.Count > 1;
}
