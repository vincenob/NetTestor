using TakeSplitter.Models;

namespace TakeSplitter.Sources;

/// <summary>
/// Where the footage lives. The local folder implementation is the only one today; a OneDrive
/// implementation backed by Microsoft Graph slots in here without touching the analysis or export code.
/// </summary>
public interface IFileSource
{
    /// <summary>Enumerate candidate video files under a root, recursively.</summary>
    Task<IReadOnlyList<MediaFile>> ListAsync(string root, CancellationToken ct = default);

    /// <summary>A path ffmpeg can open directly (local path, or a range-capable URL).</summary>
    Task<string> GetReadablePathAsync(MediaFile file, CancellationToken ct = default);

    /// <summary>Store a finished output file. Local mode just confirms the path; remote modes upload.</summary>
    Task<string> StoreOutputAsync(string localPath, string destinationFolder, string fileName, CancellationToken ct = default);
}
