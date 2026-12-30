using TakeSplitter.Analysis;
using TakeSplitter.Detection;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Pipeline;
using TakeSplitter.Sources;
using Xunit;

/// <summary>
/// Real decode through ffmpeg: three different pictures joined by hard cuts, with motion inside each,
/// must give exactly two cuts under the tape preset. Skipped when ffmpeg is not installed.
/// </summary>
public class SceneCutExtractionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ts-cut-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FfmpegTools _tools = new();

    public SceneCutExtractionTests() { Directory.CreateDirectory(Path.Combine(_dir, "footage")); }
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    [Fact]
    public async Task Hard_cuts_between_moving_pictures_are_found_and_motion_is_not()
    {
        if (!_tools.IsAvailable()) return;
        var path = Path.Combine(_dir, "footage", "00001.MP4");
        // Three 8 s scenes, each with its own motion: a test pattern with a running counter, the other
        // test pattern scrolling sideways like a pan, then colour bars cycling through hues. Cuts at 8 s and 16 s.
        var filter = "[0:v]trim=0:8,setpts=PTS-STARTPTS[a];[1:v]trim=0:8,setpts=PTS-STARTPTS[b];[2:v]trim=0:8,setpts=PTS-STARTPTS[c];[a][b][c]concat=n=3:v=1:a=0,format=yuv420p[v]";
        (await _tools.FfmpegAsync(new[]
        {
            "-y",
            "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=25:duration=8",
            "-f", "lavfi", "-i", "testsrc=size=320x180:rate=25:duration=8,scroll=horizontal=0.004",
            "-f", "lavfi", "-i", "smptebars=size=320x180:rate=25:duration=8,hue=h=t*40",
            "-filter_complex", filter, "-map", "[v]", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-t", "24", path,
        }, CancellationToken.None)).EnsureSuccess("sample");

        var analyzer = new Analyzer(_tools, new LocalFolderSource());
        var projectPath = Path.Combine(_dir, "cut.takes.json");
        var project = await analyzer.AnalyzeAsync(Path.Combine(_dir, "footage"), Preset.Tape(), projectPath, new AnalyzerOptions { BuildProxy = false }, null, CancellationToken.None);

        var takes = project.Takes.OrderBy(t => t.StartSeconds).ToList();
        Assert.Equal(3, takes.Count);
        Assert.Equal(8, takes[1].StartSeconds, 0); // within a frame or two
        Assert.Equal(16, takes[2].StartSeconds, 0);
        Assert.All(takes.Skip(1), t => Assert.True(t.Signals.Contains(Signals.VisualCut) || t.Signals.Contains(Signals.Black), string.Join(",", t.Signals)));

        var track = FeatureTrack.Load(new FeatureCache(ProjectStore.ResolveCacheDir(project, projectPath)).FeaturesPath(project.Sources[0].CacheKey!));
        Assert.Equal(FeatureTrack.CurrentVersion, track.Version);
        Assert.Equal(25, track.VideoRate);
        Assert.True(track.HasCutFeatures);
    }
}
