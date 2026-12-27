using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Sources;

namespace TakeSplitter.Export;

public sealed record ExportProgress(int Done, int Total, string Message);

/// <summary>Runs the cutter over every exportable take and writes the manifests.</summary>
public sealed class Exporter
{
    private readonly FfmpegTools _tools;
    private readonly IFileSource _files;

    public Exporter(FfmpegTools tools, IFileSource files) { _tools = tools; _files = files; }

    public static IEnumerable<Take> Exportable(Project project, ExportOptions options)
        => project.Sources.SelectMany(s => project.TakesOf(s.Id)).Where(t => options.IncludeRejected || t.Status != TakeStatus.Rejected);

    public async Task<List<ExportedTake>> ExportAsync(Project project, ExportOptions options, IProgress<ExportProgress>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(options.OutputDir);
        project.RenumberTakes();
        var cutter = new FfmpegCutter(_tools);
        var takes = Exportable(project, options).ToList();
        var results = new List<ExportedTake>();
        int index = 0;
        using var inputs = new InputBuilder();

        foreach (var source in project.Sources)
        {
            var sourceTakes = takes.Where(t => t.SourceId == source.Id).ToList();
            if (sourceTakes.Count == 0) continue;
            var paths = new List<string>();
            foreach (var f in source.Files) paths.Add(await _files.GetReadablePathAsync(f, ct));
            var inputArgs = inputs.ArgsFor(source, paths);

            foreach (var take in sourceTakes)
            {
                ct.ThrowIfCancellationRequested();
                index++;
                var fileName = NameTemplate.Render(options.NameTemplate, source, take, index, options.Container);
                var finalPath = Path.Combine(options.OutputDir, fileName);
                var (start, end) = cutter.WithHandles(source, take, options.HandleSeconds);
                progress?.Report(new ExportProgress(index - 1, takes.Count, $"{source.Name} take {take.Number} -> {fileName}"));
                if (options.DestinationFolder == null && File.Exists(finalPath) && !options.Overwrite)
                {
                    results.Add(new ExportedTake(source, take, finalPath, start, end, "exists, skipped"));
                    continue;
                }
                try
                {
                    var local = Path.Combine(options.OutputDir, fileName);
                    await cutter.CutAsync(source, take, inputArgs, options, local, ct);
                    var stored = await _files.StoreOutputAsync(local, options.DestinationFolder ?? options.OutputDir, fileName, ct);
                    results.Add(new ExportedTake(source, take, stored, start, end, null));
                }
                catch (FfmpegException ex)
                {
                    results.Add(new ExportedTake(source, take, finalPath, start, end, ex.Message));
                }
            }
        }
        progress?.Report(new ExportProgress(takes.Count, takes.Count, "writing manifest"));
        ManifestWriter.Write(options.OutputDir, project, results, options);
        if (options.DestinationFolder != null)
        {
            foreach (var name in new[] { "takes.csv", "takes.json" })
                await _files.StoreOutputAsync(Path.Combine(options.OutputDir, name), options.DestinationFolder, name, ct);
        }
        return results;
    }
}
