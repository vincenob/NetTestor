using TakeSplitter.Media;
using TakeSplitter.Models;

namespace TakeSplitter.Analysis;

/// <summary>
/// Decodes a source once at low resolution and computes <see cref="FeatureTrack"/>.
/// Video: 64x36 grey frames at the source frame rate (capped at 30). Audio: mono 16 kHz PCM in 100 ms windows.
/// </summary>
public sealed class FeatureExtractor
{
    public const int ThumbWidth = 64, ThumbHeight = 36, HistBins = 32;
    public const int BlockCols = 8, BlockRows = 6;
    /// <summary>
    /// Frames are sampled at a fixed 15 fps whatever the source rate. The cut rule was tuned at this
    /// rate; at 25 fps a stop/start on a digitised tape often spreads over two frames and the one-frame
    /// change halves, which lost about a fifth of the cuts on real footage. Sources slower than 15 fps
    /// are read at their own rate.
    /// </summary>
    public const double AnalysisRate = 15;
    /// <summary>Span, in seconds, over which a cut must complete to count as a step rather than a pan.</summary>
    public const double StepSeconds = 0.35;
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
        var track = new FeatureTrack
        {
            DurationSeconds = source.DurationSeconds,
            VideoRate = source.FrameRate > 0 ? Math.Min(source.FrameRate, AnalysisRate) : AnalysisRate,
        };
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
            "-vf", $"fps={track.VideoRate.ToString(System.Globalization.CultureInfo.InvariantCulture)},scale={ThumbWidth}:{ThumbHeight}:flags=area,format=gray",
            "-f", "rawvideo", "pipe:1",
        });
        int frameBytes = ThumbWidth * ThumbHeight;
        var buffer = new byte[frameBytes];
        var luma = new List<float>(); var std = new List<float>();
        var hists = new List<float[]>(); var blocks = new List<float[]>();
        long expectedFrames = (long)Math.Max(1, track.DurationSeconds * track.VideoRate);
        const int blockW = ThumbWidth / BlockCols, blockH = ThumbHeight / BlockRows;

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

                long sum = 0, sumSq = 0;
                var hist = new float[HistBins];
                var block = new float[BlockCols * BlockRows];
                for (int y = 0; y < ThumbHeight; y++)
                {
                    int row = y * ThumbWidth, by = y / blockH;
                    for (int x = 0; x < ThumbWidth; x++)
                    {
                        int v = buffer[row + x];
                        sum += v; sumSq += (long)v * v;
                        hist[v * HistBins / 256] += 1;
                        block[by * BlockCols + x / blockW] += v;
                    }
                }
                double mean = (double)sum / frameBytes;
                luma.Add((float)mean);
                std.Add((float)Math.Sqrt(Math.Max(0, (double)sumSq / frameBytes - mean * mean)));
                for (int i = 0; i < hist.Length; i++) hist[i] /= frameBytes;
                for (int i = 0; i < block.Length; i++) block[i] /= blockW * blockH * 255f;
                hists.Add(hist); blocks.Add(block);
                if (progress != null && luma.Count % 100 == 0) progress.Report(Math.Min(0.99, luma.Count / (double)expectedFrames));
            }
        }, ct);

        int count = luma.Count;
        int k = Math.Max(2, (int)Math.Round(StepSeconds * track.VideoRate));
        var histDiff = new float[count]; var blockDiff = new float[count];
        var histStep = new float[count]; var blockStep = new float[count];
        for (int i = 1; i < count; i++)
        {
            histDiff[i] = HistDistance(hists[i - 1], hists[i]);
            blockDiff[i] = BlockDistance(blocks[i - 1], blocks[i]);
        }
        for (int i = 1; i < count; i++)
        {
            int pre = Math.Max(0, i - 1 - k), post = Math.Min(count - 1, i + k - 1);
            // Change across the whole span on each side; a hard cut puts all of it between i-1 and i.
            float hPre = HistDistance(hists[pre], hists[i]), hPost = HistDistance(hists[i - 1], hists[post]);
            float bPre = BlockDistance(blocks[pre], blocks[i]), bPost = BlockDistance(blocks[i - 1], blocks[post]);
            histStep[i] = Math.Min(Ratio(histDiff[i], hPre), Ratio(histDiff[i], hPost));
            blockStep[i] = Math.Min(Ratio(blockDiff[i], bPre), Ratio(blockDiff[i], bPost));
        }

        track.Luma = luma.ToArray();
        track.Std = std.ToArray();
        track.HistDiff = histDiff;
        track.BlockDiff = blockDiff;
        track.HistStep = histStep;
        track.BlockStep = blockStep;
        if (track.DurationSeconds <= 0) track.DurationSeconds = count / track.VideoRate;
    }

    private static float Ratio(float change, float span) => span <= 1e-4f ? (change <= 1e-4f ? 0 : 1) : Math.Min(2, change / span);

    private static float HistDistance(float[] a, float[] b)
    {
        float d = 0;
        for (int i = 0; i < a.Length; i++) d += Math.Abs(a[i] - b[i]);
        return d / 2;
    }

    private static float BlockDistance(float[] a, float[] b)
    {
        float d = 0;
        for (int i = 0; i < a.Length; i++) d += Math.Abs(a[i] - b[i]);
        return d / a.Length;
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
