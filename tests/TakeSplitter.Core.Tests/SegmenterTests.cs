using TakeSplitter.Models;
using TakeSplitter.Segmentation;
using Xunit;

public class SegmenterTests
{
    private static Source Src(double duration) => new() { Id = "s", Name = "clip", DurationSeconds = duration };

    [Fact]
    public void Strong_evidence_splits_into_takes_and_excludes_the_gap()
    {
        var preset = Preset.Narrative();
        var evidence = new[] { new BoundaryEvidence(10, 13, Signals.Black, 1.0) };
        var takes = Segmenter.Segment(Src(30), evidence, preset);
        Assert.Equal(2, takes.Count);
        Assert.Equal((0, 10), (takes[0].StartSeconds, takes[0].EndSeconds));
        Assert.Equal((13, 30), (takes[1].StartSeconds, takes[1].EndSeconds));
        Assert.Equal(1, takes[0].Number); Assert.Equal(2, takes[1].Number);
        Assert.Contains(Signals.Black, takes[0].Signals);
    }

    [Fact]
    public void Weak_evidence_alone_is_below_threshold_but_combines()
    {
        var preset = Preset.Narrative(); // visual weight 0.6, silence 0.5, clap 0.9, threshold 0.6
        Assert.Empty(Segmenter.FindCuts(new[] { BoundaryEvidence.Point(10, Signals.VisualCut, 0.5) }, preset));
        var combined = Segmenter.FindCuts(new[]
        {
            BoundaryEvidence.Point(10, Signals.VisualCut, 0.5),
            new BoundaryEvidence(9, 12, Signals.Silence, 1.0),
            BoundaryEvidence.Point(12.5, Signals.Clap, 0.5),
        }, preset);
        var cut = Assert.Single(combined);
        Assert.Equal(9, cut.StartSeconds); Assert.Equal(12.5, cut.EndSeconds);
        Assert.True(cut.Score >= preset.CutThreshold);
        Assert.Equal(new[] { "clap", "silence", "visual" }, cut.Signals);
    }

    [Fact]
    public void Evidence_further_apart_than_merge_window_forms_separate_cuts()
    {
        var preset = Preset.Narrative();
        var cuts = Segmenter.FindCuts(new[] { BoundaryEvidence.Point(10, Signals.PtsDiscontinuity, 1), BoundaryEvidence.Point(20, Signals.PtsDiscontinuity, 1) }, preset);
        Assert.Equal(2, cuts.Count);
    }

    [Fact]
    public void Short_takes_are_merged_into_their_neighbour()
    {
        var preset = Preset.Narrative(); // min take 3 s
        var evidence = new[] { BoundaryEvidence.Point(10, Signals.PtsDiscontinuity, 1), BoundaryEvidence.Point(18, Signals.PtsDiscontinuity, 1), BoundaryEvidence.Point(19, Signals.Clap, 1) };
        // 18 and 19 cluster (merge window 3 s), so no short take there; add one explicitly below the min.
        var takes = Segmenter.Segment(Src(30), evidence, preset);
        Assert.Equal(3, takes.Count);

        var tiny = new List<Take>
        {
            new() { Id = "a", SourceId = "s", StartSeconds = 0, EndSeconds = 10, Confidence = 1 },
            new() { Id = "b", SourceId = "s", StartSeconds = 10, EndSeconds = 11, Confidence = 0.7 },
            new() { Id = "c", SourceId = "s", StartSeconds = 11, EndSeconds = 30, Confidence = 1 },
        };
        Segmenter.MergeShort(tiny, 3);
        Assert.Equal(2, tiny.Count);
        Assert.Equal(11, tiny[0].EndSeconds);
        Assert.Equal(0.7, tiny[0].Confidence);
    }

    [Fact]
    public void Confidence_is_the_weaker_boundary_and_edges_count_as_certain()
    {
        var preset = Preset.Continuous();
        var takes = Segmenter.Segment(Src(30), new[] { BoundaryEvidence.Point(10, Signals.Black, 0.8) }, preset);
        Assert.Equal(2, takes.Count);
        Assert.Equal(takes[0].Confidence, takes[1].Confidence);
        Assert.InRange(takes[0].Confidence, 0.71, 0.73); // 0.9 * 0.8
    }

    [Fact]
    public void Cut_touching_the_start_does_not_create_an_empty_take()
    {
        var takes = Segmenter.Segment(Src(30), new[] { new BoundaryEvidence(0, 2, Signals.Black, 1) }, Preset.Narrative());
        var take = Assert.Single(takes);
        Assert.Equal(2, take.StartSeconds);
    }
}
