using System.Text.Json;
using System.Text.Json.Serialization;

namespace TakeSplitter.Models;

/// <summary>Everything the CLI and the review server share, persisted as one JSON file.</summary>
public sealed class Project
{
    public int Version { get; set; } = 1;
    public string? InputPath { get; set; }
    public Preset Preset { get; set; } = Preset.Narrative();
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<Source> Sources { get; set; } = new();
    public List<Take> Takes { get; set; } = new();
    /// <summary>Directory holding features and proxies; relative paths resolve against the project file.</summary>
    public string CacheDir { get; set; } = ".takesplitter-cache";

    public IEnumerable<Take> TakesOf(string sourceId) => Takes.Where(t => t.SourceId == sourceId).OrderBy(t => t.StartSeconds);

    public void RenumberTakes()
    {
        foreach (var group in Takes.GroupBy(t => t.SourceId))
        {
            int n = 1;
            foreach (var take in group.OrderBy(t => t.StartSeconds))
                take.Number = n++;
        }
    }
}

public static class ProjectStore
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static Project Load(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<Project>(stream, JsonOptions) ?? throw new InvalidDataException($"{path} is not a TakeSplitter project");
    }

    public static void Save(Project project, string path)
    {
        project.UpdatedAt = DateTimeOffset.UtcNow;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        using (var stream = File.Create(tmp))
            JsonSerializer.Serialize(stream, project, JsonOptions);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Absolute cache directory for a project file.</summary>
    public static string ResolveCacheDir(Project project, string projectPath)
    {
        if (Path.IsPathRooted(project.CacheDir)) return project.CacheDir;
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(projectPath)) ?? ".";
        return Path.GetFullPath(Path.Combine(baseDir, project.CacheDir));
    }
}
