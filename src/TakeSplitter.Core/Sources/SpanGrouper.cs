using System.Text.RegularExpressions;
using TakeSplitter.Models;

namespace TakeSplitter.Sources;

/// <summary>
/// Reassembles recordings that the camera split across several files because of the card's
/// file-size limit (FAT32: 4 GiB, AVCHD: 2 GiB). A file continues into the next when it is a
/// size-limited file, the next file's name is numerically consecutive in the same folder, and
/// both have the same stream parameters.
/// </summary>
public static class SpanGrouper
{
    private static readonly Regex TrailingNumber = new(@"^(?<prefix>.*?)(?<num>\d+)$", RegexOptions.Compiled);

    /// <summary>Known size limits. A file within <see cref="Tolerance"/> below one of them is considered full.</summary>
    public static readonly long[] SizeLimits = { 2L * 1024 * 1024 * 1024, 4L * 1024 * 1024 * 1024 , 4L * 1000 * 1000 * 1000, 2L * 1000 * 1000 * 1000};
    public const double Tolerance = 0.03;

    public static bool LooksFull(long sizeBytes)
    {
        foreach (var limit in SizeLimits)
            if (sizeBytes <= limit && sizeBytes >= limit * (1 - Tolerance)) return true;
        return false;
    }

    public sealed record Probe(int Width, int Height, double FrameRate, string? VideoCodec);

    /// <summary>
    /// Groups the files. <paramref name="probe"/> supplies stream parameters so that two consecutive
    /// files from different cameras or settings are never joined.
    /// </summary>
    public static List<List<MediaFile>> Group(IReadOnlyList<MediaFile> files, Func<MediaFile, Probe?> probe)
    {
        var groups = new List<List<MediaFile>>();
        var ordered = files.OrderBy(f => Path.GetDirectoryName(f.Path), StringComparer.OrdinalIgnoreCase)
                           .ThenBy(f => f.Path, new NaturalComparer()).ToList();
        List<MediaFile>? current = null;
        MediaFile? prev = null;
        Probe? prevProbe = null;

        foreach (var file in ordered)
        {
            var p = probe(file);
            if (current != null && prev != null && Continues(prev, prevProbe, file, p))
            {
                current.Add(file);
            }
            else
            {
                current = new List<MediaFile> { file };
                groups.Add(current);
            }
            prev = file;
            prevProbe = p;
        }
        return groups;
    }

    private static bool Continues(MediaFile prev, Probe? prevProbe, MediaFile next, Probe? nextProbe)
    {
        if (!LooksFull(prev.SizeBytes)) return false;
        if (!string.Equals(Path.GetDirectoryName(prev.Path), Path.GetDirectoryName(next.Path), StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(Path.GetExtension(prev.Path), Path.GetExtension(next.Path), StringComparison.OrdinalIgnoreCase)) return false;
        if (!AreConsecutive(Path.GetFileNameWithoutExtension(prev.Path), Path.GetFileNameWithoutExtension(next.Path))) return false;
        if (prevProbe != null && nextProbe != null)
        {
            if (prevProbe.Width != nextProbe.Width || prevProbe.Height != nextProbe.Height) return false;
            if (Math.Abs(prevProbe.FrameRate - nextProbe.FrameRate) > 0.01) return false;
            if (!string.Equals(prevProbe.VideoCodec, nextProbe.VideoCodec, StringComparison.OrdinalIgnoreCase)) return false;
        }
        // Spanned parts are written back to back; a long gap in mtime means a separate recording.
        var gap = next.ModifiedAt - prev.ModifiedAt;
        if (gap < TimeSpan.FromSeconds(-5) || gap > TimeSpan.FromHours(6)) return false;
        return true;
    }

    public static bool AreConsecutive(string a, string b)
    {
        var ma = TrailingNumber.Match(a);
        var mb = TrailingNumber.Match(b);
        if (!ma.Success || !mb.Success) return false;
        if (!string.Equals(ma.Groups["prefix"].Value, mb.Groups["prefix"].Value, StringComparison.OrdinalIgnoreCase)) return false;
        if (!long.TryParse(ma.Groups["num"].Value, out var na) || !long.TryParse(mb.Groups["num"].Value, out var nb)) return false;
        return nb == na + 1;
    }

    /// <summary>Orders "clip2" before "clip10".</summary>
    public sealed class NaturalComparer : IComparer<string>
    {
        private static readonly Regex Chunks = new(@"\d+|\D+", RegexOptions.Compiled);
        public int Compare(string? x, string? y)
        {
            if (x == null || y == null) return string.CompareOrdinal(x, y);
            var cx = Chunks.Matches(x); var cy = Chunks.Matches(y);
            for (int i = 0; i < Math.Min(cx.Count, cy.Count); i++)
            {
                var a = cx[i].Value; var b = cy[i].Value;
                int c;
                if (char.IsDigit(a[0]) && char.IsDigit(b[0]) && long.TryParse(a, out var la) && long.TryParse(b, out var lb)) c = la.CompareTo(lb);
                else c = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
                if (c != 0) return c;
            }
            return cx.Count.CompareTo(cy.Count);
        }
    }
}
