using TakeSplitter.Analysis;
using TakeSplitter.Models;

namespace TakeSplitter.Detection;

/// <summary>A jump in the stream clock: the camera paused or restarted inside one file.</summary>
public sealed class PtsDiscontinuityDetector : IBoundaryDetector
{
    public string Signal => Signals.PtsDiscontinuity;

    public IEnumerable<BoundaryEvidence> Detect(FeatureTrack track, Preset preset)
        => track.PtsGaps.Select(g => BoundaryEvidence.Point(g.AtSeconds, Signal, 1.0, $"clock jumped {g.GapSeconds:0.0}s"));
}
