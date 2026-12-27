using System.Globalization;
using System.Text.Json;
using TakeSplitter.Models;

namespace TakeSplitter.Media;

public sealed record MediaInfo(
    double DurationSeconds, int Width, int Height, double FrameRate, string? VideoCodec, string? AudioCodec,
    int AudioChannels, bool Interlaced, string? StartTimecode, DateTimeOffset? CreationTime, string? FormatName);

public sealed class Ffprobe
{
    private readonly FfmpegTools _tools;
    public Ffprobe(FfmpegTools tools) => _tools = tools;

    public async Task<MediaInfo> ProbeAsync(string path, CancellationToken ct = default)
    {
        var result = await _tools.FfprobeAsync(new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", path }, ct);
        result.EnsureSuccess($"ffprobe {Path.GetFileName(path)}");
        using var doc = JsonDocument.Parse(result.StdOut);
        var root = doc.RootElement;
        var format = root.TryGetProperty("format", out var f) ? f : default;
        var streams = root.TryGetProperty("streams", out var s) ? s.EnumerateArray().ToList() : new List<JsonElement>();

        double duration = ParseDouble(format, "duration");
        var video = streams.FirstOrDefault(st => Str(st, "codec_type") == "video" && Str(st, "disposition.attached_pic") != "1");
        var audio = streams.FirstOrDefault(st => Str(st, "codec_type") == "audio");

        int width = 0, height = 0; double fps = 0; string? vcodec = null; bool interlaced = false; string? timecode = null;
        if (video.ValueKind == JsonValueKind.Object)
        {
            width = Int(video, "width"); height = Int(video, "height");
            vcodec = Str(video, "codec_name");
            fps = ParseRate(Str(video, "avg_frame_rate")) is > 0 and var r ? r : ParseRate(Str(video, "r_frame_rate"));
            var fieldOrder = Str(video, "field_order");
            interlaced = fieldOrder is "tt" or "bb" or "tb" or "bt";
            timecode = Tag(video, "timecode");
            if (duration <= 0) duration = ParseDouble(video, "duration");
        }
        timecode ??= Tag(format, "timecode");
        var creation = ParseDate(Tag(format, "creation_time") ?? (video.ValueKind == JsonValueKind.Object ? Tag(video, "creation_time") : null));

        return new MediaInfo(duration, width, height, fps, vcodec,
            audio.ValueKind == JsonValueKind.Object ? Str(audio, "codec_name") : null,
            audio.ValueKind == JsonValueKind.Object ? Int(audio, "channels") : 0,
            interlaced, timecode, creation, Str(format, "format_name"));
    }

    /// <summary>
    /// Scans video packet timestamps and returns the times (on the output timeline) where the
    /// presentation clock jumps by more than <paramref name="gapSeconds"/>. Cheap compared to decoding.
    /// </summary>
    public async Task<List<(double At, double Gap)>> FindPtsGapsAsync(string path, double gapSeconds, CancellationToken ct = default)
    {
        var result = await _tools.FfprobeAsync(new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time", "-of", "csv=p=0", path }, ct);
        result.EnsureSuccess($"ffprobe packets {Path.GetFileName(path)}");
        var gaps = new List<(double, double)>();
        double? first = null, prev = null;
        // Packets are in decode order; B-frames make pts non-monotonic by a frame or two, so look at a running max.
        double runningMax = double.NegativeInfinity;
        foreach (var line in result.StdOut.Split('\n'))
        {
            var text = line.Trim().TrimEnd(',');
            if (text.Length == 0 || text == "N/A") continue;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)) continue;
            first ??= pts;
            if (prev != null)
            {
                if (pts - runningMax > gapSeconds) gaps.Add((runningMax - first.Value, pts - runningMax));
                else if (runningMax - pts > gapSeconds * 2) gaps.Add((runningMax - first.Value, pts - runningMax)); // clock reset
            }
            prev = pts;
            if (pts > runningMax || runningMax - pts > gapSeconds * 2) runningMax = pts;
        }
        return gaps;
    }

    private static string? Str(JsonElement e, string dottedName)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        JsonElement cur = e;
        foreach (var part in dottedName.Split('.'))
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(part, out cur)) return null;
        }
        return cur.ValueKind switch { JsonValueKind.String => cur.GetString(), JsonValueKind.Number => cur.GetRawText(), _ => null };
    }
    private static int Int(JsonElement e, string name) => int.TryParse(Str(e, name), out var v) ? v : 0;
    private static string? Tag(JsonElement e, string name) => Str(e, "tags." + name) ?? Str(e, "tags." + name.ToUpperInvariant());
    private static double ParseDouble(JsonElement e, string name) => double.TryParse(Str(e, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    private static double ParseRate(string? rate)
    {
        if (string.IsNullOrEmpty(rate)) return 0;
        var parts = rate.Split('/');
        if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d != 0) return n / d;
        return double.TryParse(rate, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
    }
    private static DateTimeOffset? ParseDate(string? s) => DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;
}
