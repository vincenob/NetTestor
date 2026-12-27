using TakeSplitter.Analysis;
using TakeSplitter.Detection;
using TakeSplitter.Models;
using Xunit;

public class DetectorTests
{
    private static FeatureTrack Track(int seconds)
    {
        var t = new FeatureTrack { DurationSeconds = seconds, VideoRate = 5, AudioRate = 10 };
        t.Luma = Enumerable.Repeat(120f, seconds * 5).ToArray();
        t.HistDiff = new float[seconds * 5];
        t.RmsDb = Enumerable.Repeat(-30f, seconds * 10).ToArray();
        t.PeakDb = Enumerable.Repeat(-20f, seconds * 10).ToArray();
        return t;
    }

    [Fact]
    public void Silence_gap_is_reported_with_its_extent()
    {
        var track = Track(30);
        for (int i = 100; i < 130; i++) track.RmsDb[i] = -70; // 10 s .. 13 s
        var ev = Assert.Single(new SilenceGapDetector().Detect(track, Preset.Narrative()));
        Assert.Equal(10, ev.StartSeconds, 3); Assert.Equal(13, ev.EndSeconds, 3);
        Assert.InRange(ev.Strength, 0.5, 1.0);
    }

    [Fact]
    public void Short_dips_are_ignored()
    {
        var track = Track(30);
        for (int i = 100; i < 105; i++) track.RmsDb[i] = -70; // 0.5 s
        Assert.Empty(new SilenceGapDetector().Detect(track, Preset.Narrative()));
    }

    [Fact]
    public void Black_run_is_reported()
    {
        var track = Track(30);
        for (int i = 50; i < 60; i++) track.Luma[i] = 5; // 10 s .. 12 s
        var ev = Assert.Single(new BlackFrameDetector().Detect(track, Preset.Narrative()));
        Assert.Equal(10, ev.StartSeconds, 3); Assert.Equal(12, ev.EndSeconds, 3);
    }

    [Fact]
    public void Visual_cut_keeps_only_the_local_maximum_and_skips_black_transitions()
    {
        var track = Track(30);
        track.HistDiff[50] = 0.6f; track.HistDiff[51] = 0.9f; track.HistDiff[52] = 0.5f;
        track.HistDiff[100] = 0.8f; track.Luma[100] = 2; // into black: owned by the black detector
        var ev = Assert.Single(new VisualCutDetector().Detect(track, Preset.Narrative()));
        Assert.Equal(51 / 5.0, ev.StartSeconds, 3);
    }

    [Fact]
    public void Clap_is_a_transient_that_decays()
    {
        var track = Track(30);
        track.RmsDb[100] = -5; track.PeakDb[100] = -1; // sharp spike at 10.0 s, back to -30 afterwards
        var ev = Assert.Single(new ClapDetector().Detect(track, Preset.Narrative()));
        Assert.Equal(9.7, ev.StartSeconds, 2);

        var sustained = Track(30);
        for (int i = 100; i < 130; i++) { sustained.RmsDb[i] = -5; sustained.PeakDb[i] = -1; } // a loud passage, not a clap
        Assert.Empty(new ClapDetector().Detect(sustained, Preset.Narrative()));
    }

    [Fact]
    public void Pts_gaps_become_certain_boundaries()
    {
        var track = Track(30);
        track.PtsGaps.Add(new PtsGap(12.4, 30));
        var ev = Assert.Single(new PtsDiscontinuityDetector().Detect(track, Preset.Narrative()));
        Assert.Equal(1.0, ev.Strength); Assert.Equal(12.4, ev.StartSeconds);
    }

    [Fact]
    public void Tracks_without_audio_do_not_break_audio_detectors()
    {
        var track = Track(10); track.RmsDb = Array.Empty<float>(); track.PeakDb = Array.Empty<float>();
        Assert.Empty(new SilenceGapDetector().Detect(track, Preset.Narrative()));
        Assert.Empty(new ClapDetector().Detect(track, Preset.Narrative()));
    }
}
