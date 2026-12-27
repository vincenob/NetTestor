using TakeSplitter.Models;

namespace TakeSplitter.Segmentation;

/// <summary>
/// Turns detector evidence into takes. Evidence is weighted by the preset, clustered in time,
/// combined with a noisy-OR, thresholded into cut regions, and the stretches between cuts become takes.
/// </summary>
public static class Segmenter
{
    public sealed record Cut(double StartSeconds, double EndSeconds, double Score, IReadOnlyList<string> Signals);

    public static List<Cut> FindCuts(IEnumerable<BoundaryEvidence> evidence, Preset preset)
    {
        var weighted = evidence
            .Select(e => (Evidence: e, Weight: Math.Clamp(preset.Weight(e.Signal) * e.Strength, 0, 1)))
            .Where(x => x.Weight > 0)
            .OrderBy(x => x.Evidence.StartSeconds)
            .ToList();

        var cuts = new List<Cut>();
        int i = 0;
        while (i < weighted.Count)
        {
            double start = weighted[i].Evidence.StartSeconds, end = weighted[i].Evidence.EndSeconds;
            double notCut = 1 - weighted[i].Weight;
            var signals = new HashSet<string> { weighted[i].Evidence.Signal };
            int j = i + 1;
            while (j < weighted.Count && weighted[j].Evidence.StartSeconds <= end + preset.MergeWindowSeconds)
            {
                end = Math.Max(end, weighted[j].Evidence.EndSeconds);
                notCut *= 1 - weighted[j].Weight;
                signals.Add(weighted[j].Evidence.Signal);
                j++;
            }
            double score = 1 - notCut;
            if (score >= preset.CutThreshold) cuts.Add(new Cut(start, end, score, signals.OrderBy(s => s).ToList()));
            i = j;
        }
        return cuts;
    }

    public static List<Take> Segment(Source source, IEnumerable<BoundaryEvidence> evidence, Preset preset)
        => Segment(source, FindCuts(evidence, preset), preset);

    public static List<Take> Segment(Source source, IReadOnlyList<Cut> cuts, Preset preset)
    {
        double duration = source.DurationSeconds;
        var takes = new List<Take>();
        var edge = new Cut(0, 0, 1.0, new[] { Signals.SourceEdge });
        Cut prev = edge;
        double cursor = 0;

        void Emit(double start, double end, Cut before, Cut after)
        {
            if (end - start <= 0.05) return;
            takes.Add(new Take
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                SourceId = source.Id,
                StartSeconds = Math.Round(start, 3),
                EndSeconds = Math.Round(end, 3),
                Confidence = Math.Round(Math.Min(before.Score, after.Score), 3),
                Signals = before.Signals.Concat(after.Signals).Where(s => s != Signals.SourceEdge).Distinct().OrderBy(s => s).ToList(),
            });
        }

        foreach (var cut in cuts.OrderBy(c => c.StartSeconds))
        {
            var clampedStart = Math.Clamp(cut.StartSeconds, 0, duration);
            Emit(cursor, clampedStart, prev, cut);
            cursor = Math.Max(cursor, Math.Clamp(cut.EndSeconds, 0, duration));
            prev = cut;
        }
        Emit(cursor, duration, prev, new Cut(duration, duration, 1.0, new[] { Signals.SourceEdge }));

        MergeShort(takes, preset.MinTakeSeconds);
        int n = 1;
        foreach (var t in takes) t.Number = n++;
        return takes;
    }

    /// <summary>A take shorter than the minimum is folded into its neighbour; the cut that made it was a false alarm.</summary>
    internal static void MergeShort(List<Take> takes, double minSeconds)
    {
        bool changed = true;
        while (changed && takes.Count > 1)
        {
            changed = false;
            for (int i = 0; i < takes.Count; i++)
            {
                if (takes[i].DurationSeconds >= minSeconds) continue;
                if (i > 0)
                {
                    takes[i - 1].EndSeconds = takes[i].EndSeconds;
                    takes[i - 1].Confidence = Math.Min(takes[i - 1].Confidence, takes[i].Confidence);
                    takes[i - 1].Signals = takes[i - 1].Signals.Union(takes[i].Signals).OrderBy(s => s).ToList();
                }
                else
                {
                    takes[i + 1].StartSeconds = takes[i].StartSeconds;
                    takes[i + 1].Confidence = Math.Min(takes[i + 1].Confidence, takes[i].Confidence);
                }
                takes.RemoveAt(i);
                changed = true;
                break;
            }
        }
    }
}
