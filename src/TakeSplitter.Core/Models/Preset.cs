namespace TakeSplitter.Models;

/// <summary>Detector thresholds and signal weights tuned for a kind of shoot.</summary>
public sealed class Preset
{
    public required string Name { get; set; }
    public Dictionary<string, double> Weights { get; set; } = new();
    /// <summary>Weighted evidence within one cluster must reach this to become a cut.</summary>
    public double CutThreshold { get; set; } = 0.6;
    /// <summary>Evidence closer together than this is treated as one boundary.</summary>
    public double MergeWindowSeconds { get; set; } = 3.0;
    public double MinTakeSeconds { get; set; } = 3.0;

    // Silence
    public double SilenceDbfs { get; set; } = -45;
    public double MinSilenceSeconds { get; set; } = 1.5;
    // Black frames
    public double BlackLumaMax { get; set; } = 18;
    public double MinBlackSeconds { get; set; } = 0.6;
    // Visual cut
    public double VisualCutMinDiff { get; set; } = 0.45;
    // Clap
    public double ClapRiseDb { get; set; } = 18;
    public double ClapMinDbfs { get; set; } = -22;
    // PTS
    public double PtsGapSeconds { get; set; } = 1.0;

    public double Weight(string signal) => Weights.TryGetValue(signal, out var w) ? w : 0;

    public static Preset Narrative() => new()
    {
        Name = "narrative",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Clap] = 0.9, [Signals.Silence] = 0.5, [Signals.Black] = 0.8, [Signals.VisualCut] = 0.2 },
        CutThreshold = 0.6, MinTakeSeconds = 3, MergeWindowSeconds = 3,
    };

    public static Preset Interview() => new()
    {
        Name = "interview",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Clap] = 0.5, [Signals.Silence] = 0.7, [Signals.Black] = 0.8, [Signals.VisualCut] = 0.3 },
        CutThreshold = 0.6, MinTakeSeconds = 5, MergeWindowSeconds = 3, MinSilenceSeconds = 2.5,
    };

    public static Preset Event() => new()
    {
        Name = "event",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Clap] = 0.3, [Signals.Silence] = 0.8, [Signals.Black] = 0.9, [Signals.VisualCut] = 0.2 },
        CutThreshold = 0.7, MinTakeSeconds = 10, MergeWindowSeconds = 4, MinSilenceSeconds = 3,
    };

    public static Preset Continuous() => new()
    {
        Name = "continuous",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Clap] = 0.6, [Signals.Silence] = 0.6, [Signals.Black] = 0.9, [Signals.VisualCut] = 0.5 },
        CutThreshold = 0.5, MinTakeSeconds = 5, MergeWindowSeconds = 2,
    };

    public static IReadOnlyList<string> Names => new[] { "narrative", "interview", "event", "continuous" };

    public static Preset ByName(string name) => name.ToLowerInvariant() switch
    {
        "narrative" => Narrative(),
        "interview" => Interview(),
        "event" => Event(),
        "continuous" => Continuous(),
        _ => throw new ArgumentException($"Unknown preset '{name}'. Known: {string.Join(", ", Names)}"),
    };
}
