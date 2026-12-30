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
    // Blank frames (black, or any flat colour such as the blue of a capture device with no signal)
    public double BlackLumaMax { get; set; } = 18;
    /// <summary>Spatial luma standard deviation (0..255) below which a frame has no picture.</summary>
    public double FlatStdMax { get; set; } = 6;
    public double MinBlackSeconds { get; set; } = 0.6;
    // Scene cut (see SceneCutDetector)
    /// <summary>Block-mean change at the cut, 0..1.</summary>
    public double CutMinBlockDiff { get; set; } = 0.12;
    /// <summary>Histogram change at the cut, 0..1, for the histogram branch.</summary>
    public double CutMinHistDiff { get; set; } = 0.3;
    /// <summary>The change at the cut over the largest frame-to-frame change within 0.4 s.</summary>
    public double CutMinIsolation { get; set; } = 1.5;
    /// <summary>Share of the change over a third of a second that happens in the one frame.</summary>
    public double CutMinStep { get; set; } = 0.75;
    // Clap: a sharp transient well above the floor and near full scale; home video peaks constantly at -20.
    public double ClapRiseDb { get; set; } = 20;
    public double ClapMinDbfs { get; set; } = -12;
    // PTS
    public double PtsGapSeconds { get; set; } = 1.0;

    public double Weight(string signal) => Weights.TryGetValue(signal, out var w) ? w : 0;

    /// <summary>
    /// Camcorder tapes and other footage where every take is a camera stop/start: a hard cut or a blank
    /// gap, and nothing else. Audio is ignored; home video is never silent at the right moments.
    /// </summary>
    public static Preset Tape() => new()
    {
        Name = "tape",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Black] = 1.0, [Signals.VisualCut] = 1.0, [Signals.Clap] = 0, [Signals.Silence] = 0 },
        CutThreshold = 0.5, MinTakeSeconds = 2, MergeWindowSeconds = 1.0, MinBlackSeconds = 0.3,
    };

    public static Preset Narrative() => new()
    {
        Name = "narrative",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Clap] = 0.9, [Signals.Silence] = 0.5, [Signals.Black] = 0.8, [Signals.VisualCut] = 0.6 },
        CutThreshold = 0.6, MinTakeSeconds = 3, MergeWindowSeconds = 3,
    };

    public static Preset Interview() => new()
    {
        Name = "interview",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Clap] = 0.5, [Signals.Silence] = 0.7, [Signals.Black] = 0.8, [Signals.VisualCut] = 0.6 },
        CutThreshold = 0.6, MinTakeSeconds = 5, MergeWindowSeconds = 3, MinSilenceSeconds = 2.5,
    };

    public static Preset Event() => new()
    {
        Name = "event",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Clap] = 0.3, [Signals.Silence] = 0.8, [Signals.Black] = 0.9, [Signals.VisualCut] = 0.6 },
        CutThreshold = 0.7, MinTakeSeconds = 10, MergeWindowSeconds = 4, MinSilenceSeconds = 3,
    };

    public static Preset Continuous() => new()
    {
        Name = "continuous",
        Weights = new() { [Signals.PtsDiscontinuity] = 1.0, [Signals.Clap] = 0.6, [Signals.Silence] = 0.6, [Signals.Black] = 0.9, [Signals.VisualCut] = 0.8 },
        CutThreshold = 0.5, MinTakeSeconds = 5, MergeWindowSeconds = 2,
    };

    public static IReadOnlyList<string> Names => new[] { "tape", "narrative", "interview", "event", "continuous" };

    public static Preset ByName(string name) => name.ToLowerInvariant() switch
    {
        "tape" => Tape(),
        "narrative" => Narrative(),
        "interview" => Interview(),
        "event" => Event(),
        "continuous" => Continuous(),
        _ => throw new ArgumentException($"Unknown preset '{name}'. Known: {string.Join(", ", Names)}"),
    };
}
