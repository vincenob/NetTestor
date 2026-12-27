namespace TakeSplitter.Models;

/// <summary>Names of the detectors; also used as preset weight keys and take signal labels.</summary>
public static class Signals
{
    public const string PtsDiscontinuity = "pts";
    public const string Clap = "clap";
    public const string Silence = "silence";
    public const string Black = "black";
    public const string VisualCut = "visual";
    public const string SourceEdge = "edge";
}

/// <summary>
/// A hint from one detector that a take boundary lies in [Start, End].
/// Point events have Start == End. Strength is 0..1 before preset weighting.
/// </summary>
public sealed record BoundaryEvidence(double StartSeconds, double EndSeconds, string Signal, double Strength, string? Note = null)
{
    public double Mid => (StartSeconds + EndSeconds) / 2;
    public static BoundaryEvidence Point(double t, string signal, double strength, string? note = null) => new(t, t, signal, strength, note);
}
