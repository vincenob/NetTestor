using TakeSplitter.Media;
using TakeSplitter.Models;

namespace TakeSplitter.Analysis;

/// <summary>Writes the small H.264 proxy the review page scrubs through.</summary>
public sealed class ProxyBuilder
{
    private readonly FfmpegTools _tools;
    public int Height { get; init; } = 360;
    public int Fps { get; init; } = 15;
    public int Crf { get; init; } = 28;

    public ProxyBuilder(FfmpegTools tools) => _tools = tools;

    public async Task BuildAsync(Source source, IReadOnlyList<string> inputArgs, string outputPath, CancellationToken ct)
    {
        var filters = new List<string>();
        if (source.Interlaced) filters.Add("yadif=mode=0");
        filters.Add($"scale=-2:{Height}");
        filters.Add($"fps={Fps}");
        var args = new List<string>(inputArgs)
        {
            "-sn", "-dn", "-map", "0:v:0",
            "-vf", string.Join(",", filters),
            "-c:v", "libx264", "-preset", "veryfast", "-crf", Crf.ToString(), "-pix_fmt", "yuv420p",
        };
        if (source.AudioChannels > 0) args.AddRange(new[] { "-map", "0:a:0", "-c:a", "aac", "-b:a", "96k", "-ac", "2" });
        else args.Add("-an");
        args.AddRange(new[] { "-movflags", "+faststart", outputPath });
        var tmp = outputPath + ".part.mp4";
        args[^1] = tmp;
        var result = await _tools.FfmpegAsync(args, ct);
        result.EnsureSuccess($"proxy for {source.Name}");
        File.Move(tmp, outputPath, overwrite: true);
    }
}
