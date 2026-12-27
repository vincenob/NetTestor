using TakeSplitter.Models;
using TakeSplitter.Sources;
using Xunit;

public class SpanGrouperTests
{
    private static readonly long TwoGiB = 2L * 1024 * 1024 * 1024;
    private static MediaFile F(string path, long size, int minute = 0) => new() { Path = path, SizeBytes = size, ModifiedAt = new DateTimeOffset(2024, 5, 1, 10, minute, 0, TimeSpan.Zero) };
    private static readonly SpanGrouper.Probe Hd = new(1920, 1080, 29.97, "h264");

    [Fact]
    public void Full_consecutive_files_are_one_source()
    {
        var files = new[] { F("/card/STREAM/00000.MTS", TwoGiB - 4096, 0), F("/card/STREAM/00001.MTS", TwoGiB - 4096, 15), F("/card/STREAM/00002.MTS", 700_000_000, 30), F("/card/STREAM/00003.MTS", 500_000_000, 45) };
        var groups = SpanGrouper.Group(files, _ => Hd);
        Assert.Equal(2, groups.Count);
        Assert.Equal(3, groups[0].Count);
        Assert.Single(groups[1]);
    }

    [Fact]
    public void Four_GiB_limit_counts_too()
    {
        var files = new[] { F("/c/MVI_0001.MP4", 4L * 1024 * 1024 * 1024 - 1_000_000), F("/c/MVI_0002.MP4", 100_000_000) };
        var groups = SpanGrouper.Group(files, _ => Hd);
        Assert.Single(groups);
    }

    [Fact]
    public void Different_stream_parameters_are_never_joined()
    {
        var files = new[] { F("/c/00000.MTS", TwoGiB - 100), F("/c/00001.MTS", 1000) };
        var groups = SpanGrouper.Group(files, f => f.Path.EndsWith("00000.MTS") ? Hd : new SpanGrouper.Probe(1280, 720, 59.94, "h264"));
        Assert.Equal(2, groups.Count);
    }

    [Fact]
    public void Non_consecutive_names_or_other_folders_split()
    {
        Assert.Equal(2, SpanGrouper.Group(new[] { F("/c/00000.MTS", TwoGiB - 100), F("/c/00002.MTS", 1000) }, _ => Hd).Count);
        Assert.Equal(2, SpanGrouper.Group(new[] { F("/c/a/00000.MTS", TwoGiB - 100), F("/c/b/00001.MTS", 1000) }, _ => Hd).Count);
    }

    [Fact]
    public void Natural_order_sorts_numbers_numerically()
    {
        var sorted = new[] { "clip10", "clip2", "clip1" }.OrderBy(s => s, new SpanGrouper.NaturalComparer()).ToArray();
        Assert.Equal(new[] { "clip1", "clip2", "clip10" }, sorted);
        Assert.True(SpanGrouper.AreConsecutive("00009", "00010"));
        Assert.False(SpanGrouper.AreConsecutive("A00001", "B00002"));
    }
}
