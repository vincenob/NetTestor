using TakeSplitter.Analysis;
using TakeSplitter.Detection;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Segmentation;
using TakeSplitter.Sources;

namespace TakeSplitter.Pipeline;

public sealed record AnalysisProgress(string Stage, string? SourceName, double? Fraction, string? Message = null);

public sealed record AnalyzerOptions
{
    public bool BuildProxy { get; init; } = true;
    /// <summary>Ignore cached features and proxies.</summary>
    public bool Force { get; init; } = false;
    /// <summary>Stop with an error instead of a warning when a file is an un-downloaded cloud placeholder.</summary>
    public bool RefuseCloudPlaceholders { get; init; } = false;
}

/// <summary>
/// scan -> probe -> group spans -> features -> detect -> segment, saving the project after every source so
/// a long run can be resumed.
/// </summary>
public sealed class Analyzer
{
    private readonly FfmpegTools _tools;
    private readonly IFileSource _files;
    private readonly Ffprobe _probe;

    public Analyzer(FfmpegTools tools, IFileSource files)
    {
        _tools = tools; _files = files; _probe = new Ffprobe(tools);
    }

    public async Task<Project> AnalyzeAsync(string inputPath, Preset preset, string projectPath, AnalyzerOptions options,
        IProgress<AnalysisProgress>? progress, CancellationToken ct)
    {
        var project = File.Exists(projectPath) ? ProjectStore.Load(projectPath) : new Project();
        project.InputPath = Directory.Exists(inputPath) || File.Exists(inputPath) ? Path.GetFullPath(inputPath) : inputPath;
        project.Preset = preset;
        var cache = new FeatureCache(ProjectStore.ResolveCacheDir(project, projectPath));

        progress?.Report(new AnalysisProgress("scan", null, null, inputPath));
        var files = await _files.ListAsync(inputPath, ct);
        if (files.Count == 0) throw new FileNotFoundException($"No video files under {inputPath}");

        var placeholders = files.Where(f => LocalFolderSource.IsCloudPlaceholder(f.Path)).ToList();
        if (placeholders.Count > 0)
        {
            var msg = $"{placeholders.Count} file(s) are cloud placeholders (OneDrive Files On-Demand); reading them downloads them in full.";
            if (options.RefuseCloudPlaceholders) throw new IOException(msg);
            progress?.Report(new AnalysisProgress("warning", null, null, msg));
        }

        // Probe every file; probes are cheap and span grouping needs them.
        var infos = new Dictionary<string, MediaInfo>();
        int probed = 0;
        foreach (var f in files)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new AnalysisProgress("probe", Path.GetFileName(f.Path), probed / (double)files.Count));
            try
            {
                var info = await _probe.ProbeAsync(await _files.GetReadablePathAsync(f, ct), ct);
                if (info.Width == 0) { progress?.Report(new AnalysisProgress("warning", Path.GetFileName(f.Path), null, "no video stream, skipped")); continue; }
                infos[f.Path] = info;
                f.DurationSeconds = info.DurationSeconds;
            }
            catch (FfmpegException ex)
            {
                progress?.Report(new AnalysisProgress("warning", Path.GetFileName(f.Path), null, "unreadable, skipped: " + ex.Message));
            }
            probed++;
        }
        var usable = files.Where(f => infos.ContainsKey(f.Path)).ToList();

        var groups = SpanGrouper.Group(usable, f => infos.TryGetValue(f.Path, out var i) ? new SpanGrouper.Probe(i.Width, i.Height, i.FrameRate, i.VideoCodec) : null);
        var sources = groups.Select(g => BuildSource(g, infos)).ToList();

        // Keep takes of sources already analysed (same cache key) unless forced.
        var previous = project.Sources.ToDictionary(s => s.CacheKey ?? s.Id);
        project.Sources = sources;
        project.Takes.RemoveAll(t => !sources.Any(s => s.Id == t.SourceId));

        using var inputs = new InputBuilder();
        var extractor = new FeatureExtractor(_tools);
        var proxyBuilder = new ProxyBuilder(_tools);
        int done = 0;
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            var key = source.CacheKey!;
            var paths = new List<string>();
            foreach (var f in source.Files) paths.Add(await _files.GetReadablePathAsync(f, ct));
            var inputArgs = inputs.ArgsFor(source, paths);

            FeatureTrack track;
            if (!options.Force && cache.HasFeatures(key) && FeatureTrack.IsCurrent(cache.FeaturesPath(key)))
            {
                progress?.Report(new AnalysisProgress("features", source.Name, 1, "cached"));
                track = FeatureTrack.Load(cache.FeaturesPath(key));
            }
            else
            {
                var p = progress == null ? null : new Progress<double>(f => progress.Report(new AnalysisProgress("features", source.Name, f)));
                track = await extractor.ExtractAsync(source, inputArgs, paths, preset, p, ct);
                track.Save(cache.FeaturesPath(key));
            }
            if (source.DurationSeconds <= 0) source.DurationSeconds = track.DurationSeconds;

            if (options.BuildProxy && (options.Force || !cache.HasProxy(key)))
            {
                progress?.Report(new AnalysisProgress("proxy", source.Name, null));
                await proxyBuilder.BuildAsync(source, inputArgs, cache.ProxyPath(key), ct);
            }

            bool keepExisting = !options.Force && previous.ContainsKey(key) && project.Takes.Any(t => t.SourceId == source.Id && t.Status != TakeStatus.Proposed);
            if (!keepExisting)
            {
                progress?.Report(new AnalysisProgress("detect", source.Name, null));
                project.Takes.RemoveAll(t => t.SourceId == source.Id);
                var evidence = Detectors.RunAll(track, preset);
                project.Takes.AddRange(Segmenter.Segment(source, evidence, preset));
            }
            else progress?.Report(new AnalysisProgress("detect", source.Name, null, "kept reviewed takes"));

            done++;
            ProjectStore.Save(project, projectPath);
            progress?.Report(new AnalysisProgress("source-done", source.Name, done / (double)sources.Count, $"{project.Takes.Count(t => t.SourceId == source.Id)} takes"));
        }

        project.RenumberTakes();
        ProjectStore.Save(project, projectPath);
        return project;
    }

    /// <summary>Re-runs detection and segmentation from cached features, for a different preset or thresholds.</summary>
    public static Project Resegment(Project project, string projectPath, Preset preset, bool keepReviewed = true)
    {
        var cache = new FeatureCache(ProjectStore.ResolveCacheDir(project, projectPath));
        project.Preset = preset;
        foreach (var source in project.Sources)
        {
            if (source.CacheKey == null || !cache.HasFeatures(source.CacheKey)) continue;
            if (keepReviewed && project.Takes.Any(t => t.SourceId == source.Id && t.Status != TakeStatus.Proposed)) continue;
            var track = FeatureTrack.Load(cache.FeaturesPath(source.CacheKey));
            project.Takes.RemoveAll(t => t.SourceId == source.Id);
            project.Takes.AddRange(Segmenter.Segment(source, Detectors.RunAll(track, preset), preset));
        }
        project.RenumberTakes();
        ProjectStore.Save(project, projectPath);
        return project;
    }

    private static Source BuildSource(List<MediaFile> files, Dictionary<string, MediaInfo> infos)
    {
        var first = infos[files[0].Path];
        var key = FeatureCache.KeyFor(files);
        var name = Path.GetFileNameWithoutExtension(files[0].Path);
        if (files.Count > 1) name += $"-{Path.GetFileNameWithoutExtension(files[^1].Path)}";
        return new Source
        {
            Id = key[..8],
            Name = name,
            Files = files,
            DurationSeconds = files.Sum(f => infos[f.Path].DurationSeconds),
            Width = first.Width, Height = first.Height, FrameRate = first.FrameRate,
            VideoCodec = first.VideoCodec, AudioCodec = first.AudioCodec, AudioChannels = first.AudioChannels,
            Interlaced = first.Interlaced, StartTimecode = first.StartTimecode,
            RecordedAt = first.CreationTime ?? files[0].ModifiedAt.AddSeconds(-files.Sum(f => infos[f.Path].DurationSeconds)),
            CacheKey = key,
        };
    }
}
