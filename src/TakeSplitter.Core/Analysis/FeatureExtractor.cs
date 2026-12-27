using TakeSplitter.Media;
using TakeSplitter.Models;

namespace TakeSplitter.Analysis;

/// <summary>
/// Decodes a source once at low resolution and computes <see cref="FeatureTrack"/>.
/// Video: 32x18 grey frames at 5 fps. Audio: mono 16 kHz PCM in 100 ms windows.
/// </summary>
public sealed class FeatureExtractor
{
    public const int ThumbWidth = 32, ThumbHeight = 18, HistBins = 16;
    public const int SampleRate = 16000;
    private readonly FfmpegTools _tools;
    private readonly Ffprobe _probe;

    public FeatureExtractor(FfmpegTools tools)
    {
        _tools = tools;
        _probe = new Ffprobe(tools);
    }

    public async Task<FeatureTrack> ExtractAsync(Source source, IReadOnlyList<string> inputArgs, IReadOnlyList<string> filePaths, Preset preset,
        IProgress<double>? progress, CancellationToken ct)
    {
        var track = new FeatureTrack { DurationSeconds = source.DurationSeconds };
        var videoTask = ExtractVideoAsync(inputArgs, track, progress, ct);
        var audioTask = source.AudioChannels > 0 ? ExtractAudioAsync(inputArgs, track, ct) : Task.CompletedTask;
        var ptsTask = ExtractPtsGapsAsync(filePaths, source, preset, track, ct);
        await Task.WhenAll(videoTask, audioTask, ptsTask);
        return track;
    }

    private async Task ExtractVideoAsync(IReadOnlyList<string> inputArgs, FeatureTrack track, IProgress<double>? progress, CancellationToken ct)
    {
        var args = inputArgs.Concat(new[]
        {
            "-an", "-sn", "-dn",
            "-vf", $"fps={track.VideoRate},scale={ThumbWidth}:{ThumbHeight}:flags=area,format=gray",
            "-f", "rawvideo", "pipe:1",
        });
        var luma = new List<float>(); var hist = new List<float>();
        int frameBytes = ThumbWidth * ThumbHeight;
        var buffer = new byte[frameBytes];
        var prevHist = new int[HistBins]; var curHist = new int[HistBins];
        bool havePrev = false;
        long expectedFrames = (long)Math.Max(1, track.DurationSeconds * track.VideoRate);

        await _tools.StreamFfmpegAsync(args, async (stream, token) =>
        {
            while (true)
            {
                int read = 0;
                while (read < frameBytes)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(read, frameBytes - read), token);
                    if (n == 0) break;
                    read += n;
                }
                if (read < frameBytes) break;

                long sum = 0; Array.Clear(curHist);
                foreach (var b in buffer) { sum += b; curHist[b >> 4]++; }
                luma.Add((float)sum / frameBytes);
                if (havePrev)
                {
                    int diff = 0;
                    for (int i = 0; i < HistBins; i++) diff += Math.Abs(curHist[i] - prevHist[i]);
                    hist.Add(diff / (2f * frameBytes));
                }
                else hist.Add(0);
                (prevHist, curHist) = (curHist, prevHist);
                havePrev = true;
                if (progress != null && luma.Count % 50 == 0) progress.Report(Math.Min(0.99, luma.Count / (double)expectedFrames));
            }
        }, ct);

        track.Luma = luma.ToArray();
        track.HistDiff = hist.ToArray();
        if (track.DurationSeconds <= 0) track.DurationSeconds = luma.Count / track.VideoRate;
    }

    private async Task ExtractAudioAsync(IReadOnlyList<string> inputArgs, FeatureTrack track, CancellationToken ct)
    {
        var args = inputArgs.Concat(new[] { "-vn", "-sn", "-dn", "-ac", "1", "-ar", SampleRate.ToString(), "-f", "s16le", "pipe:1" });
        int windowSamples = (int)(SampleRate / track.AudioRate);
        int windowBytes = windowSamples * 2;
        var rms = new List<float>(); var peak = new List<float>();
        var buffer = new byte[windowBytes];

        await _tools.StreamFfmpegAsync(args, async (stream, token) =>
        {
            while (true)
            {
                int read = 0;
                while (read < windowBytes)
                {
                    int n = await stream.ReadAsync(buffer.AsMemory(read, windowBytes - read), token);
                    if (n == 0) break;
                    read += n;
                }
                if (read < 2) break;
                int samples = read / 2;
                double sumSq = 0; int max = 0;
                for (int i = 0; i < samples; i++)
                {
                    int s = (short)(buffer[2 * i] | (buffer[2 * i + 1] << 8));
                    sumSq += (double)s * s;
                    int a = Math.Abs(s); if (a > max) max = a;
                }
                rms.Add(ToDb(Math.Sqrt(sumSq / samples) / 32768.0));
                peak.Add(ToDb(max / 32768.0));
                if (read < windowBytes) break;
            }
        }, ct);

        track.RmsDb = rms.ToArray();
        track.PeakDb = peak.ToArray();
    }

    private async Task ExtractPtsGapsAsync(IReadOnlyList<string> filePaths, Source source, Preset preset, FeatureTrack track, CancellationToken ct)
    {
        double offset = 0;
        var gaps = new List<PtsGap>();
        for (int i = 0; i < filePaths.Count; i++)
        {
            foreach (var (at, gap) in await _probe.FindPtsGapsAsync(filePaths[i], preset.PtsGapSeconds, ct))
                gaps.Add(new PtsGap(offset + at, gap));
            offset += i < source.Files.Count ? source.Files[i].DurationSeconds : 0;
        }
        track.PtsGaps = gaps;
    }

    public static float ToDb(double linear) => linear <= 1e-5 ? -100f : (float)(20 * Math.Log10(linear));
}
