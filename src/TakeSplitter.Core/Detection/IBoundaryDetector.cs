using TakeSplitter.Analysis;
using TakeSplitter.Models;

namespace TakeSplitter.Detection;

public interface IBoundaryDetector
{
    string Signal { get; }
    IEnumerable<BoundaryEvidence> Detect(FeatureTrack track, Preset preset);
}

public static class Detectors
{
    public static IReadOnlyList<IBoundaryDetector> All() => new IBoundaryDetector[]
    {
        new PtsDiscontinuityDetector(), new SilenceGapDetector(), new ClapDetector(), new BlackFrameDetector(), new VisualCutDetector(),
    };

    public static List<BoundaryEvidence> RunAll(FeatureTrack track, Preset preset)
        => All().SelectMany(d => d.Detect(track, preset)).OrderBy(e => e.StartSeconds).ToList();

    /// <summary>Finds runs of consecutive indices where <paramref name="predicate"/> holds, at least <paramref name="minLength"/> long.</summary>
    internal static IEnumerable<(int Start, int EndExclusive)> Runs(int count, Func<int, bool> predicate, int minLength)
    {
        int runStart = -1;
        for (int i = 0; i <= count; i++)
        {
            bool hit = i < count && predicate(i);
            if (hit && runStart < 0) runStart = i;
            else if (!hit && runStart >= 0)
            {
                if (i - runStart >= minLength) yield return (runStart, i);
                runStart = -1;
            }
        }
    }

    internal static double Clamp01(double v) => Math.Clamp(v, 0, 1);
}
