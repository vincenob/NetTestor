using System.Globalization;
using System.Text;
using System.Text.Json;
using TakeSplitter.Models;

namespace TakeSplitter.Export;

public sealed record ExportedTake(Source Source, Take Take, string OutputPath, double ExportStart, double ExportEnd, string? Error);

/// <summary>Writes the CSV and JSON manifests next to the exported takes.</summary>
public static class ManifestWriter
{
    public static void Write(string outputDir, Project project, IReadOnlyList<ExportedTake> exported, ExportOptions options)
    {
        var csv = new StringBuilder();
        csv.AppendLine("take_file,source,source_files,take_number,in_seconds,out_seconds,duration_seconds,export_in,export_out,confidence,signals,status,scene,label,error");
        foreach (var e in exported)
        {
            csv.Append(Csv(Path.GetFileName(e.OutputPath))).Append(',')
               .Append(Csv(e.Source.Name)).Append(',')
               .Append(Csv(string.Join(";", e.Source.Files.Select(f => f.Path)))).Append(',')
               .Append(e.Take.Number).Append(',')
               .Append(N(e.Take.StartSeconds)).Append(',').Append(N(e.Take.EndSeconds)).Append(',').Append(N(e.Take.DurationSeconds)).Append(',')
               .Append(N(e.ExportStart)).Append(',').Append(N(e.ExportEnd)).Append(',')
               .Append(N(e.Take.Confidence)).Append(',')
               .Append(Csv(string.Join("+", e.Take.Signals))).Append(',')
               .Append(e.Take.Status.ToString().ToLowerInvariant()).Append(',')
               .Append(Csv(e.Take.Scene ?? "")).Append(',').Append(Csv(e.Take.Label ?? "")).Append(',')
               .Append(Csv(e.Error ?? "")).AppendLine();
        }
        File.WriteAllText(Path.Combine(outputDir, "takes.csv"), csv.ToString(), new UTF8Encoding(false));

        var json = new
        {
            exportedAt = DateTimeOffset.UtcNow,
            preset = project.Preset.Name,
            mode = options.Mode.ToString().ToLowerInvariant(),
            handleSeconds = options.HandleSeconds,
            takes = exported.Select(e => new
            {
                file = Path.GetFileName(e.OutputPath),
                source = e.Source.Name,
                sourceFiles = e.Source.Files.Select(f => f.Path),
                number = e.Take.Number,
                inSeconds = e.Take.StartSeconds,
                outSeconds = e.Take.EndSeconds,
                exportIn = e.ExportStart,
                exportOut = e.ExportEnd,
                confidence = e.Take.Confidence,
                signals = e.Take.Signals,
                status = e.Take.Status.ToString().ToLowerInvariant(),
                scene = e.Take.Scene,
                label = e.Take.Label,
                error = e.Error,
            }),
        };
        File.WriteAllText(Path.Combine(outputDir, "takes.json"), JsonSerializer.Serialize(json, ProjectStore.JsonOptions));
    }

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Csv(string s) => s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
