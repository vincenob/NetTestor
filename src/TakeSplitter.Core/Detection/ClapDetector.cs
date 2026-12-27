using TakeSplitter.Analysis;
using TakeSplitter.Models;

namespace TakeSplitter.Detection;

/// <summary>
/// A slate clap: a sharp rise above the preceding noise floor that decays again within a few hundred
/// milliseconds. The boundary is placed just before the clap so the slate stays in the take.
/// </summary>
public sealed class ClapDetector : IBoundaryDetector
{
    public string Signal => Signals.Clap;
    public double LeadSeconds { get; init; } = 0.3;

    public IEnumerable<BoundaryEvidence> Detect(FeatureTrack track, Preset preset)
    {
        if (!track.HasAudio) yield break;
        var rms = track.RmsDb; var peak = track.PeakDb;
        int floorWindows = (int)Math.Round(0.5 * track.AudioRate); // 500 ms of context
        int decayWindows = (int)Math.Round(0.3 * track.AudioRate);  // must be quieter 300 ms later
        double lastEmitted = double.NegativeInfinity;

        for (int i = floorWindows + 1; i + decayWindows < rms.Length; i++)
        {
            if (peak[i] < preset.ClapMinDbfs) continue;
            double floor = 0; int n = 0;
            for (int j = i - floorWindows - 1; j < i - 1; j++) { floor += Math.Max(rms[j], -80); n++; }
            floor /= Math.Max(1, n);
            double rise = rms[i] - floor;
            if (rise < preset.ClapRiseDb) continue;
            if (rms[i + decayWindows] > rms[i] - 8) continue; // sustained sound, not a transient
            double t = Math.Max(0, track.AudioTime(i) - LeadSeconds);
            if (track.AudioTime(i) - lastEmitted < 1.0) continue;
            lastEmitted = track.AudioTime(i);
            double strength = Detectors.Clamp01(0.5 + 0.5 * (rise - preset.ClapRiseDb) / 15);
            yield return BoundaryEvidence.Point(t, Signal, strength, $"+{rise:0} dB transient");
        }
    }
}
