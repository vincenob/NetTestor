using System.Globalization;
using TakeSplitter.Media;
using TakeSplitter.Models;

namespace TakeSplitter.Export;

public enum CutMode
{
    /// <summary>Stream copy: instant and lossless, but cuts land on the nearest keyframes.</summary>
    Copy,
    /// <summary>Frame-accurate re-encode with libx264 and AAC.</summary>
    Reencode,
}

public sealed record ExportOptions
{
    /// <summary>Local folder where cuts are written. In local mode this is also the final destination.</summary>
    public required string OutputDir { get; init; }
    /// <summary>Where <see cref="Sources.IFileSource.StoreOutputAsync"/> puts finished files (a remote folder id for OneDrive). Null means OutputDir.</summary>
    public string? DestinationFolder { get; init; }
    public CutMode Mode { get; init; } = CutMode.Copy;
    /// <summary>Extra seconds kept before and after each take, clamped to the source.</summary>
    public double HandleSeconds { get; init; } = 2.0;
    public string NameTemplate { get; init; } = Export.NameTemplate.Default;
    public string Container { get; init; } = "mp4";
    public bool IncludeRejected { get; init; } = false;
    public bool Overwrite { get; init; } = false;
    public int Crf { get; init; } = 18;
    public string X264Preset { get; init; } = "medium";
}

/// <summary>Cuts one take out of a source with ffmpeg.</summary>
public sealed class FfmpegCutter
{
    private readonly FfmpegTools _tools;
    public FfmpegCutter(FfmpegTools tools) => _tools = tools;

    public (double Start, double End) WithHandles(Source source, Take take, double handles)
        => (Math.Max(0, take.StartSeconds - handles), source.DurationSeconds > 0 ? Math.Min(source.DurationSeconds, take.EndSeconds + handles) : take.EndSeconds + handles);

    public async Task CutAsync(Source source, Take take, IReadOnlyList<string> inputArgs, ExportOptions options, string outputPath, CancellationToken ct)
    {
        var (start, end) = WithHandles(source, take, options.HandleSeconds);
        var args = new List<string> { "-ss", F(start) };
        args.AddRange(inputArgs);
        args.AddRange(new[] { "-t", F(end - start), "-map", "0:v:0", "-map", "0:a?", "-sn", "-dn" });

        bool mp4Like = options.Container is "mp4" or "mov" or "m4v";
        if (options.Mode == CutMode.Copy)
        {
            args.AddRange(new[] { "-c:v", "copy" });
            // MP4 cannot carry Blu-ray PCM; everything else copies through.
            if (mp4Like && (source.AudioCodec?.StartsWith("pcm", StringComparison.OrdinalIgnoreCase) ?? false))
                args.AddRange(new[] { "-c:a", "aac", "-b:a", "256k" });
            else
                args.AddRange(new[] { "-c:a", "copy" });
            args.AddRange(new[] { "-avoid_negative_ts", "make_zero" });
        }
        else
        {
            if (source.Interlaced) args.AddRange(new[] { "-vf", "yadif=mode=0" });
            args.AddRange(new[] { "-c:v", "libx264", "-crf", options.Crf.ToString(), "-preset", options.X264Preset, "-pix_fmt", "yuv420p" });
            args.AddRange(new[] { "-c:a", "aac", "-b:a", "192k" });
        }

        var recorded = source.RecordedAt?.AddSeconds(start);
        if (recorded != null) args.AddRange(new[] { "-metadata", "creation_time=" + recorded.Value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture) });
        var tc = Timecode.Shift(source.StartTimecode, start, source.FrameRate);
        if (tc != null) args.AddRange(new[] { "-metadata", "timecode=" + tc });
        args.AddRange(new[] { "-metadata", $"comment=TakeSplitter take {take.Number} of {source.Name} [{F(take.StartSeconds)}-{F(take.EndSeconds)}]" });
        if (mp4Like) args.AddRange(new[] { "-movflags", "+faststart" });

        var tmp = Path.Combine(Path.GetDirectoryName(outputPath)!, "." + Path.GetFileName(outputPath) + ".part" + Path.GetExtension(outputPath));
        args.Add(tmp);
        try
        {
            var result = await _tools.FfmpegAsync(args, ct);
            result.EnsureSuccess($"cut take {take.Number} of {source.Name}");
            File.Move(tmp, outputPath, overwrite: true);
        }
        finally { if (File.Exists(tmp)) { try { File.Delete(tmp); } catch { } } }
    }

    private static string F(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);
}
