using System.Text.Json;
using TakeSplitter.Models;

namespace TakeSplitter.Analysis;

public sealed record PtsGap(double AtSeconds, double GapSeconds);

/// <summary>
/// Low-rate per-frame features extracted once from the proxy decode. All detectors run on this,
/// so retuning thresholds never needs the footage again.
/// </summary>
public sealed class FeatureTrack
{
    public double DurationSeconds { get; set; }
    /// <summary>Video samples per second.</summary>
    public double VideoRate { get; set; } = 5;
    /// <summary>Audio windows per second.</summary>
    public double AudioRate { get; set; } = 10;
    /// <summary>Mean luma 0..255 per video sample.</summary>
    public float[] Luma { get; set; } = Array.Empty<float>();
    /// <summary>Normalised histogram distance to the previous sample, 0..1.</summary>
    public float[] HistDiff { get; set; } = Array.Empty<float>();
    /// <summary>RMS level in dBFS per audio window (-100 for digital silence).</summary>
    public float[] RmsDb { get; set; } = Array.Empty<float>();
    /// <summary>Peak level in dBFS per audio window.</summary>
    public float[] PeakDb { get; set; } = Array.Empty<float>();
    public List<PtsGap> PtsGaps { get; set; } = new();
    public bool HasAudio => RmsDb.Length > 0;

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
}
