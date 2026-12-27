using TakeSplitter.Export;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Pipeline;
using TakeSplitter.Sources;
using Xunit;

/// <summary>
/// Builds a synthetic 30 s recording with ffmpeg (test pattern + tone, with two 3 s black-and-silent gaps),
/// runs the whole pipeline and exports. Skipped when ffmpeg is not installed.
/// </summary>
public class EndToEndTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "takesplit-e2e-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FfmpegTools _tools = new();

    public EndToEndTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private async Task<string> MakeSampleAsync(string name, int seconds, string gaps)
    {
        var path = Path.Combine(_dir, "footage", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var result = await _tools.FfmpegAsync(new[]
        {
            "-f", "lavfi", "-i", $"testsrc=size=320x180:rate=25:duration={seconds}",
            "-f", "lavfi", "-i", $"sine=frequency=440:sample_rate=48000:duration={seconds}",
            "-filter_complex", $"[0:v]drawbox=enable='{gaps}':color=black:t=fill[v];[1:a]volume=enable='{gaps}':volume=0[a]",
            "-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-preset", "ultrafast", "-g", "12", "-pix_fmt", "yuv420p", "-c:a", "aac",
            "-metadata", "creation_time=2024-05-01T14:30:00Z", path,
        }, CancellationToken.None);
        result.EnsureSuccess("sample");
        return path;
    }

    [Fact]
    public async Task Analyze_then_export_produces_one_file_per_take()
    {
        if (!_tools.IsAvailable()) return; // ffmpeg not installed on this machine

        await MakeSampleAsync("00000.MP4", 30, "between(t,10,13)+between(t,20,23)");
        var projectPath = Path.Combine(_dir, "shoot.takes.json");
        var analyzer = new Analyzer(_tools, new LocalFolderSource());
        var project = await analyzer.AnalyzeAsync(Path.Combine(_dir, "footage"), Preset.Narrative(), projectPath, new AnalyzerOptions { BuildProxy = true }, null, CancellationToken.None);

        var source = Assert.Single(project.Sources);
        Assert.Equal(320, source.Width); Assert.Equal(25, source.FrameRate, 2); Assert.Equal(1, source.AudioChannels);
        Assert.Equal(new DateTimeOffset(2024, 5, 1, 14, 30, 0, TimeSpan.Zero), source.RecordedAt);

        var takes = project.TakesOf(source.Id).ToList();
        Assert.Equal(3, takes.Count);
        Assert.Equal(0, takes[0].StartSeconds, 0); Assert.Equal(10, takes[0].EndSeconds, 0);
        Assert.Equal(13, takes[1].StartSeconds, 0); Assert.Equal(20, takes[1].EndSeconds, 0);
        Assert.Equal(23, takes[2].StartSeconds, 0); Assert.Equal(30, takes[2].EndSeconds, 0);
        Assert.All(takes, t => Assert.Contains(Signals.Black, t.Signals));
        Assert.All(takes, t => Assert.Contains(Signals.Silence, t.Signals));

        var cacheDir = ProjectStore.ResolveCacheDir(project, projectPath);
        Assert.True(File.Exists(Path.Combine(cacheDir, source.CacheKey!, "proxy.mp4")));
        Assert.True(File.Exists(Path.Combine(cacheDir, source.CacheKey!, "features.json")));

        // Second run hits the cache and keeps the result.
        var again = await analyzer.AnalyzeAsync(Path.Combine(_dir, "footage"), Preset.Narrative(), projectPath, new AnalyzerOptions(), null, CancellationToken.None);
        Assert.Equal(3, again.Takes.Count);

        var outDir = Path.Combine(_dir, "out");
        var exporter = new Exporter(_tools, new LocalFolderSource());
        var results = await exporter.ExportAsync(project, new ExportOptions { OutputDir = outDir, Mode = CutMode.Copy, HandleSeconds = 1 }, null, CancellationToken.None);
        Assert.Equal(3, results.Count);
        Assert.All(results, r => Assert.Null(r.Error));
        Assert.True(File.Exists(Path.Combine(outDir, "takes.csv")));
        Assert.True(File.Exists(Path.Combine(outDir, "takes.json")));

        var probe = new Ffprobe(_tools);
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal($"20240501_00000_T0{i + 1}.mp4", Path.GetFileName(results[i].OutputPath));
            var info = await probe.ProbeAsync(results[i].OutputPath);
            // take + 1 s handle each side, clamped at the source edges; stream copy snaps to keyframes (GOP = 0.48 s)
            double expected = results[i].ExportEnd - results[i].ExportStart;
            Assert.InRange(info.DurationSeconds, expected - 1.0, expected + 1.0);
            Assert.Equal("h264", info.VideoCodec); Assert.Equal("aac", info.AudioCodec);
        }

        var reencoded = await exporter.ExportAsync(project, new ExportOptions { OutputDir = Path.Combine(_dir, "out2"), Mode = CutMode.Reencode, HandleSeconds = 0, X264Preset = "ultrafast" }, null, CancellationToken.None);
        var info2 = await probe.ProbeAsync(reencoded[1].OutputPath);
        Assert.InRange(info2.DurationSeconds, 6.9, 7.1);
    }

    [Fact]
    public async Task Resegment_with_another_preset_uses_cached_features()
    {
        if (!_tools.IsAvailable()) return;
        await MakeSampleAsync("clip.mp4", 20, "between(t,8,10)");
        var projectPath = Path.Combine(_dir, "p.takes.json");
        var analyzer = new Analyzer(_tools, new LocalFolderSource());
        var project = await analyzer.AnalyzeAsync(Path.Combine(_dir, "footage"), Preset.Narrative(), projectPath, new AnalyzerOptions { BuildProxy = false }, null, CancellationToken.None);
        Assert.Equal(2, project.Takes.Count);

        // Event preset wants 10 s takes minimum and 3 s of silence: the 2 s gap no longer counts and the 8 s take merges.
        var again = Analyzer.Resegment(project, projectPath, Preset.Event());
        Assert.Single(again.Takes);
    }
}
