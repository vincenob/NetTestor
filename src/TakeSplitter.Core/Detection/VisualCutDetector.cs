using TakeSplitter.Analysis;
using TakeSplitter.Models;

namespace TakeSplitter.Detection;

/// <summary>Abrupt change of picture content. Weak on its own: a fast pan looks the same.</summary>
public sealed class VisualCutDetector : IBoundaryDetector
{
    public string Signal => Signals.VisualCut;

    public IEnumerable<BoundaryEvidence> Detect(FeatureTrack track, Preset preset)
    {
        double lastEmitted = double.NegativeInfinity;
        for (int i = 1; i < track.HistDiff.Length; i++)
        {
            float d = track.HistDiff[i];
            if (d < preset.VisualCutMinDiff) continue;
            // Ignore transitions into or out of black; the black detector owns those.
            if (track.Luma[i] < preset.BlackLumaMax || track.Luma[i - 1] < preset.BlackLumaMax) continue;
            // Keep the strongest sample within a one-second neighbourhood.
            int lo = Math.Max(1, i - (int)track.VideoRate / 2), hi = Math.Min(track.HistDiff.Length - 1, i + (int)track.VideoRate / 2);
            bool isLocalMax = true;
            for (int j = lo; j <= hi; j++) if (track.HistDiff[j] > d || (track.HistDiff[j] == d && j < i)) { isLocalMax = false; break; }
            if (!isLocalMax) continue;
            double t = track.VideoTime(i);
            if (t - lastEmitted < 1.0) continue;
            lastEmitted = t;
            double strength = Detectors.Clamp01(0.5 + 0.5 * (d - preset.VisualCutMinDiff) / Math.Max(0.05, 1 - preset.VisualCutMinDiff));
            yield return BoundaryEvidence.Point(t, Signal, strength, $"histogram change {d:0.00}");
        }
    }
}
