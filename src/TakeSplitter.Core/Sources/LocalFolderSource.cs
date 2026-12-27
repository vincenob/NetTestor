using TakeSplitter.Models;

namespace TakeSplitter.Sources;

public sealed class LocalFolderSource : IFileSource
{
    public static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mts", ".m2ts", ".mp4", ".mov", ".mxf", ".avi", ".mkv", ".m4v", ".mpg", ".mpeg", ".ts", ".3gp", ".wmv", ".mod", ".tod",
    };

    public Task<IReadOnlyList<MediaFile>> ListAsync(string root, CancellationToken ct = default)
    {
        root = Path.GetFullPath(root);
        IEnumerable<string> paths;
        if (File.Exists(root)) paths = new[] { root };
        else if (Directory.Exists(root))
            paths = Directory.EnumerateFiles(root, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.Hidden | FileAttributes.System })
                .Where(p => VideoExtensions.Contains(Path.GetExtension(p)));
        else throw new DirectoryNotFoundException(root);

        var list = new List<MediaFile>();
        foreach (var p in paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var info = new FileInfo(p);
            if (info.Length == 0) continue;
            list.Add(new MediaFile { Path = info.FullName, SizeBytes = info.Length, ModifiedAt = info.LastWriteTimeUtc });
        }
        return Task.FromResult<IReadOnlyList<MediaFile>>(list);
    }

    /// <summary>
    /// OneDrive Files On-Demand placeholders have the "recall on data access" attribute. Reading one silently
    /// downloads the whole file, so callers should warn before analysis.
    /// </summary>
    public static bool IsCloudPlaceholder(string path)
    {
        const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
        const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
        const FileAttributes Offline = FileAttributes.Offline;
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & (RecallOnDataAccess | RecallOnOpen | Offline)) != 0;
        }
        catch { return false; }
    }

    public Task<string> GetReadablePathAsync(MediaFile file, CancellationToken ct = default) => Task.FromResult(file.Path);

    public Task<string> StoreOutputAsync(string localPath, string destinationFolder, string fileName, CancellationToken ct = default)
    {
        Directory.CreateDirectory(destinationFolder);
        var dest = Path.Combine(destinationFolder, fileName);
        if (!string.Equals(Path.GetFullPath(localPath), Path.GetFullPath(dest), StringComparison.Ordinal))
            File.Move(localPath, dest, overwrite: true);
        return Task.FromResult(dest);
    }
}
