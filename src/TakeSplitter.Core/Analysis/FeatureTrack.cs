using System.Text.Json;
using TakeSplitter.Models;

namespace TakeSplitter.Analysis;

public sealed record PtsGap(double AtSeconds, double GapSeconds);

/// <summary>
/// Per-frame features extracted once from a single decode. All detectors run on this,
/// so retuning thresholds never needs the footage again.
/// </summary>
public sealed class FeatureTrack
{
    /// <summary>Bump when the extracted arrays change meaning; older cached tracks are re-extracted.</summary>
    public const int CurrentVersion = 2;
    public int Version { get; set; } = CurrentVersion;

    public double DurationSeconds { get; set; }
    /// <summary>Video samples per second (the source frame rate, capped).</summary>
    public double VideoRate { get; set; } = 25;
    /// <summary>Audio windows per second.</summary>
    public double AudioRate { get; set; } = 10;
    /// <summary>Mean luma 0..255 per video sample.</summary>
    public float[] Luma { get; set; } = Array.Empty<float>();
    /// <summary>Spatial standard deviation of luma per sample; near zero for a blank (black, blue, grey) frame.</summary>
    public float[] Std { get; set; } = Array.Empty<float>();
    /// <summary>Normalised histogram distance to the previous sample, 0..1.</summary>
    public float[] HistDiff { get; set; } = Array.Empty<float>();
    /// <summary>Mean absolute difference of coarse block means to the previous sample, 0..1.</summary>
    public float[] BlockDiff { get; set; } = Array.Empty<float>();
    /// <summary>
    /// How step-like the histogram change at this sample is: the change to the previous frame divided by
    /// the change over a third of a second on either side, min of the two sides. Near 1 for a hard cut,
    /// well below 1 during a pan, where the change accumulates gradually.
    /// </summary>
    public float[] HistStep { get; set; } = Array.Empty<float>();
    /// <summary>Same as <see cref="HistStep"/> for the block means.</summary>
    public float[] BlockStep { get; set; } = Array.Empty<float>();
    /// <summary>RMS level in dBFS per audio window (-100 for digital silence).</summary>
    public float[] RmsDb { get; set; } = Array.Empty<float>();
    /// <summary>Peak level in dBFS per audio window.</summary>
    public float[] PeakDb { get; set; } = Array.Empty<float>();
    public List<PtsGap> PtsGaps { get; set; } = new();
    public bool HasAudio => RmsDb.Length > 0;
    public bool HasCutFeatures => BlockDiff.Length == Luma.Length && BlockStep.Length == Luma.Length && Std.Length == Luma.Length;

    public double VideoTime(int index) => index / VideoRate;
    public double AudioTime(int index) => index / AudioRate;

    public void Save(string path)
    {
        using var s = File.Create(path);
        JsonSerializer.Serialize(s, this, ProjectStore.JsonOptions);
    }

    public static FeatureTrack Load(string path)
    {
        using var s = File.OpenRead(path);
        return JsonSerializer.Deserialize<FeatureTrack>(s, ProjectStore.JsonOptions) ?? throw new InvalidDataException(path);
    }

    /// <summary>True when a cached file was written by the current extractor.</summary>
    public static bool IsCurrent(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            using var doc = JsonDocument.Parse(s);
            return doc.RootElement.TryGetProperty("version", out var v) && v.GetInt32() == CurrentVersion;
        }
        catch { return false; }
    }
}
