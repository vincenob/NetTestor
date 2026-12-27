namespace TakeSplitter.Models;

public enum TakeStatus { Proposed, Confirmed, Rejected }

/// <summary>A proposed or confirmed take on a source's timeline, in seconds.</summary>
public sealed class Take
{
    public required string Id { get; set; }
    public required string SourceId { get; set; }
    public int Number { get; set; }
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; }
    /// <summary>0..1, the weaker of the two boundaries that define the take.</summary>
    public double Confidence { get; set; }
    public List<string> Signals { get; set; } = new();
    public string? Scene { get; set; }
    public string? Label { get; set; }
    public TakeStatus Status { get; set; } = TakeStatus.Proposed;
    public double DurationSeconds => Math.Max(0, EndSeconds - StartSeconds);
}
