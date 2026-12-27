using TakeSplitter.Analysis;
using TakeSplitter.Models;

namespace TakeSplitter.Detection;

/// <summary>Stretches of near-silence between takes: "cut", a pause, a reset.</summary>
public sealed class SilenceGapDetector : IBoundaryDetector
{
    public string Signal => Signals.Silence;

    public IEnumerable<BoundaryEvidence> Detect(FeatureTrack track, Preset preset)
    {
        if (!track.HasAudio) yield break;
        int minWindows = Math.Max(1, (int)Math.Round(preset.MinSilenceSeconds * track.AudioRate));
        foreach (var (start, end) in Detectors.Runs(track.RmsDb.Length, i => track.RmsDb[i] < preset.SilenceDbfs, minWindows))
        {
            double t0 = track.AudioTime(start), t1 = track.AudioTime(end);
            double dur = t1 - t0;
            double strength = Detectors.Clamp01(0.5 + 0.5 * (dur - preset.MinSilenceSeconds) / (2 * preset.MinSilenceSeconds));
            yield return new BoundaryEvidence(t0, t1, Signal, strength, $"{dur:0.0}s below {preset.SilenceDbfs} dBFS");
        }
    }
}
