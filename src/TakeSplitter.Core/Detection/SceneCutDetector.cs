using TakeSplitter.Analysis;
using TakeSplitter.Models;

namespace TakeSplitter.Detection;

/// <summary>
/// A hard cut: the picture changes in one frame and is stable on both sides. Tuned on digitised
/// camcorder tapes, where every stop/start of the camera leaves exactly this and nothing else.
/// Two tests keep pans and whip pans out: the change at the cut must stand well above the
/// frame-to-frame change nearby (isolation), and it must account for nearly all of the change over
/// a third of a second on either side (step). Either the block means or the grey histogram may carry it.
/// </summary>
public sealed class SceneCutDetector : IBoundaryDetector
{
    public string Signal => Signals.VisualCut;

    public IEnumerable<BoundaryEvidence> Detect(FeatureTrack track, Preset preset)
    {
        if (!track.HasCutFeatures) yield break;
        var b = track.BlockDiff; var d = track.HistDiff; var bs = track.BlockStep; var hs = track.HistStep;
        int n = b.Length;
        int radius = Math.Max(2, (int)Math.Round(0.4 * track.VideoRate));
        double lastEmitted = double.NegativeInfinity;

        for (int i = radius + 1; i < n - radius; i++)
        {
            // Blank frames (black, blue, no signal) belong to the black detector.
            if (IsBlank(track, preset, i) || IsBlank(track, preset, i - 1)) continue;

            float nb = 0, nh = 0;
            for (int j = i - radius; j <= i + radius; j++)
            {
                if (j == i) continue;
                if (b[j] > nb) nb = b[j];
                if (d[j] > nh) nh = d[j];
            }
            // Must be the strongest change in its neighbourhood on at least one measure.
            if (b[i] < nb && d[i] < nh) continue;

            double isoB = b[i] / Math.Max(nb, 0.03), isoH = d[i] / Math.Max(nh, 0.05);
            bool blockCut = bs[i] >= preset.CutMinStep &&
                            ((b[i] >= preset.CutMinBlockDiff && isoB >= preset.CutMinIsolation) ||
                             (b[i] >= preset.CutMinBlockDiff / 2 && isoB >= preset.CutMinIsolation + 1.0));
            bool histCut = hs[i] >= preset.CutMinStep + 0.05 && d[i] >= preset.CutMinHistDiff && isoH >= preset.CutMinIsolation - 0.2 && b[i] >= preset.CutMinBlockDiff * 0.8;
            if (!blockCut && !histCut) continue;

            double t = track.VideoTime(i);
            if (t - lastEmitted < 0.5) continue;
            lastEmitted = t;

            double iso = Math.Max(isoB / preset.CutMinIsolation, isoH / Math.Max(0.5, preset.CutMinIsolation - 0.2));
            double step = Math.Max(bs[i], hs[i]);
            double strength = Detectors.Clamp01(0.55 + 0.3 * Math.Min(1, (iso - 1) / 2) + 0.15 * Math.Min(1, (step - preset.CutMinStep) / 0.25));
            yield return BoundaryEvidence.Point(t, Signal, strength, blockCut ? $"cut, change {b[i]:0.00} ({isoB:0.0}x surroundings)" : $"cut, histogram {d[i]:0.00} ({isoH:0.0}x surroundings)");
        }
    }

    internal static bool IsBlank(FeatureTrack track, Preset preset, int i)
        => track.Luma[i] < preset.BlackLumaMax || (track.Std.Length > i && track.Std[i] < preset.FlatStdMax);
}
