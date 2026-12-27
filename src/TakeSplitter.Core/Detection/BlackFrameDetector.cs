using TakeSplitter.Analysis;
using TakeSplitter.Models;

namespace TakeSplitter.Detection;

/// <summary>Lens cap, hand over the lens, or a fade to black between takes.</summary>
public sealed class BlackFrameDetector : IBoundaryDetector
{
    public string Signal => Signals.Black;

    public IEnumerable<BoundaryEvidence> Detect(FeatureTrack track, Preset preset)
    {
        int minFrames = Math.Max(1, (int)Math.Round(preset.MinBlackSeconds * track.VideoRate));
        foreach (var (start, end) in Detectors.Runs(track.Luma.Length, i => track.Luma[i] < preset.BlackLumaMax, minFrames))
        {
            double t0 = track.VideoTime(start), t1 = track.VideoTime(end);
            double strength = Detectors.Clamp01(0.7 + 0.3 * ((t1 - t0) - preset.MinBlackSeconds) / preset.MinBlackSeconds);
            yield return new BoundaryEvidence(t0, t1, Signal, strength, $"{t1 - t0:0.0}s black");
        }
    }
}
