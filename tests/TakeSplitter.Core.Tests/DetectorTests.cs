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
        t.Std = Enumerable.Repeat(40f, seconds * 5).ToArray();
        t.HistDiff = new float[seconds * 5]; t.BlockDiff = new float[seconds * 5];
        t.HistStep = new float[seconds * 5]; t.BlockStep = new float[seconds * 5];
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
    public void Blank_blue_frames_count_as_no_picture()
    {
        var track = Track(30);
        for (int i = 50; i < 60; i++) { track.Luma[i] = 29; track.Std[i] = 1; } // the blue a capture device shows with no signal
        var ev = Assert.Single(new BlackFrameDetector().Detect(track, Preset.Tape()));
        Assert.Equal(10, ev.StartSeconds, 3); Assert.Equal(12, ev.EndSeconds, 3);
        Assert.Contains("blank", ev.Note);
    }

    [Fact]
    public void Scene_cut_is_an_isolated_step_and_a_pan_is_not()
    {
        var track = Track(40);
        // Handheld jitter everywhere.
        for (int i = 1; i < track.BlockDiff.Length; i++) { track.BlockDiff[i] = 0.03f; track.HistDiff[i] = 0.05f; track.BlockStep[i] = 0.3f; track.HistStep[i] = 0.3f; }
        // A hard cut at 10 s: one big change, step-like on both sides.
        track.BlockDiff[50] = 0.3f; track.HistDiff[50] = 0.4f; track.BlockStep[50] = 0.98f; track.HistStep[50] = 0.95f;
        // A whip pan at 20 s..21 s: big changes every frame, nothing step-like.
        for (int i = 100; i < 105; i++) { track.BlockDiff[i] = 0.35f; track.HistDiff[i] = 0.8f; track.BlockStep[i] = 0.4f; track.HistStep[i] = 0.3f; }
        // Into black at 30 s: owned by the black detector.
        track.BlockDiff[150] = 0.5f; track.BlockStep[150] = 1f; track.Luma[150] = 2; track.Std[150] = 0;

        var ev = Assert.Single(new SceneCutDetector().Detect(track, Preset.Tape()));
        Assert.Equal(10.0, ev.StartSeconds, 3);
        Assert.InRange(ev.Strength, 0.6, 1.0);
    }

    [Fact]
    public void Scene_cut_needs_the_cut_features()
    {
        var track = Track(10); track.BlockDiff = Array.Empty<float>();
        Assert.Empty(new SceneCutDetector().Detect(track, Preset.Tape()));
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
