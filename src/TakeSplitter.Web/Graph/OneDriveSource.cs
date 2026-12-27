using TakeSplitter.Models;
using TakeSplitter.Sources;

namespace TakeSplitter.Web.Graph;

/// <summary>
/// Footage that lives in OneDrive. Files are pulled to a local working folder the first time ffmpeg
/// needs them and outputs are pushed back with upload sessions. The engine never knows the difference.
/// </summary>
public sealed class OneDriveSource : IFileSource
{
    private readonly GraphClient _graph;
    private readonly string _localDir;
    private readonly Action<string>? _log;
    private readonly SemaphoreSlim _downloadLock = new(1, 1);
    private readonly Dictionary<string, string> _folderPaths = new();

    public HashSet<string> ExcludeFolderIds { get; } = new();
    public long BytesDownloaded { get; private set; }
    public Action<long, long>? DownloadProgress { get; set; }

    public OneDriveSource(GraphClient graph, string localDir, Action<string>? log = null)
    {
        _graph = graph; _localDir = localDir; _log = log;
    }

    public async Task<IReadOnlyList<MediaFile>> ListAsync(string root, CancellationToken ct = default)
    {
        var files = new List<MediaFile>();
        var rootItem = await _graph.GetItemAsync(root, ct);
        _folderPaths[rootItem.Id] = rootItem.Path;
        if (!rootItem.IsFolder)
        {
            if (IsVideo(rootItem)) files.Add(ToMediaFile(rootItem));
            return files;
        }
        var queue = new Queue<DriveItem>(); queue.Enqueue(rootItem);
        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var folder = queue.Dequeue();
            foreach (var item in await _graph.ListChildrenAsync(folder.Id, ct))
            {
                if (item.IsFolder)
                {
                    _folderPaths[item.Id] = item.Path;
                    if (!ExcludeFolderIds.Contains(item.Id)) queue.Enqueue(item);
                }
                else if (IsVideo(item) && item.Size > 0) files.Add(ToMediaFile(item));
            }
        }
        return files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsVideo(DriveItem item) => item.IsVideo || LocalFolderSource.VideoExtensions.Contains(Path.GetExtension(item.Name));
    private static MediaFile ToMediaFile(DriveItem item) => new() { Path = item.Path, RemoteId = item.Id, SizeBytes = item.Size, ModifiedAt = item.Modified };

    public string LocalPathFor(MediaFile file)
    {
        var relative = file.Path.TrimStart('/').Replace('\\', '/');
        var parts = relative.Split('/').Select(p => LocalFolderSource.VideoExtensions.Contains(Path.GetExtension(p)) || true ? Sanitize(p) : p);
        return Path.Combine(new[] { _localDir, "footage" }.Concat(parts).ToArray());
    }

    public async Task<string> GetReadablePathAsync(MediaFile file, CancellationToken ct = default)
    {
        if (file.RemoteId == null) return file.Path;
        var local = LocalPathFor(file);
        await _downloadLock.WaitAsync(ct);
        try
        {
            if (File.Exists(local) && (file.SizeBytes == 0 || new FileInfo(local).Length == file.SizeBytes)) return local;
            _log?.Invoke($"downloading {file.Path} ({file.SizeBytes / 1048576.0:0} MB)");
            long last = 0;
            await _graph.DownloadAsync(file.RemoteId, local, new Progress<long>(b => { BytesDownloaded += b - last; last = b; DownloadProgress?.Invoke(b, file.SizeBytes); }), ct);
            return local;
        }
        finally { _downloadLock.Release(); }
    }

    public async Task<string> StoreOutputAsync(string localPath, string destinationFolder, string fileName, CancellationToken ct = default)
    {
        _log?.Invoke($"uploading {fileName} ({new FileInfo(localPath).Length / 1048576.0:0} MB)");
        var item = await _graph.UploadAsync(destinationFolder, fileName, localPath, null, ct);
        try { File.Delete(localPath); } catch { }
        _folderPaths.TryGetValue(destinationFolder, out var folderPath);
        return "onedrive:" + (folderPath ?? item.ParentPath).TrimEnd('/') + "/" + fileName;
    }

    /// <summary>Removes downloaded footage, keeping the working folder itself.</summary>
    public void DeleteDownloads()
    {
        var dir = Path.Combine(_localDir, "footage");
        if (Directory.Exists(dir)) { try { Directory.Delete(dir, true); } catch { } }
    }

    private static string Sanitize(string segment)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var s = new string(segment.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
        return s.Length == 0 ? "_" : s;
    }
}
