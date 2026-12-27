using TakeSplitter.Models;

namespace TakeSplitter.Media;

/// <summary>
/// Builds the ffmpeg input arguments for a source. A spanned source becomes a concat-demuxer list so
/// that every downstream step sees one continuous timeline.
/// </summary>
public sealed class InputBuilder : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public IReadOnlyList<string> ArgsFor(Source source, IReadOnlyList<string> readablePaths)
    {
        if (readablePaths.Count == 1) return new[] { "-i", readablePaths[0] };
        var list = Path.Combine(Path.GetTempPath(), $"takesplit-{source.Id}-{Guid.NewGuid():N}.txt");
        File.WriteAllLines(list, readablePaths.Select(p => $"file '{p.Replace("'", "'\\''")}'"));
        _tempFiles.Add(list);
        return new[] { "-f", "concat", "-safe", "0", "-i", list };
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles) { try { File.Delete(f); } catch { } }
        _tempFiles.Clear();
    }
}
