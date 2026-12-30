using TakeSplitter.Analysis;
using TakeSplitter.Models;

namespace TakeSplitter.Detection;

/// <summary>
/// No picture: lens cap, a fade to black, or the blank blue/grey frames a capture device shows
/// where a tape has no recording. Any frame with almost no spatial detail counts, whatever its colour.
/// </summary>
public sealed class BlackFrameDetector : IBoundaryDetector
{
    public string Signal => Signals.Black;

    public IEnumerable<BoundaryEvidence> Detect(FeatureTrack track, Preset preset)
    {
        int minFrames = Math.Max(1, (int)Math.Round(preset.MinBlackSeconds * track.VideoRate));
        foreach (var (start, end) in Detectors.Runs(track.Luma.Length, i => SceneCutDetector.IsBlank(track, preset, i), minFrames))
        {
            double t0 = track.VideoTime(start), t1 = track.VideoTime(end);
            double strength = Detectors.Clamp01(0.7 + 0.3 * ((t1 - t0) - preset.MinBlackSeconds) / preset.MinBlackSeconds);
            bool dark = track.Luma[start] < preset.BlackLumaMax;
            yield return new BoundaryEvidence(t0, t1, Signal, strength, $"{t1 - t0:0.0}s {(dark ? "black" : "blank")}");
        }
    }
}
