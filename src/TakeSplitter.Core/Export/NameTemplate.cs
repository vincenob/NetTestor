using System.Globalization;
using System.Text.RegularExpressions;
using TakeSplitter.Models;

namespace TakeSplitter.Export;

/// <summary>
/// Output file naming. Tokens: {date} {time} {source} {take} {scene} {label} {start} {index} {ext}.
/// A token may carry a .NET format, e.g. {take:000}. Unknown tokens render empty.
/// </summary>
public static class NameTemplate
{
    public const string Default = "{date}_{source}_T{take:00}";
    private static readonly Regex Token = new(@"\{(?<name>[a-zA-Z]+)(?::(?<fmt>[^}]*))?\}", RegexOptions.Compiled);
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars().Concat(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }).Distinct().ToArray();

    public static string Render(string template, Source source, Take take, int globalIndex, string extension)
    {
        var recorded = source.RecordedAt ?? source.Files.FirstOrDefault()?.ModifiedAt ?? DateTimeOffset.UtcNow;
        var takeStart = recorded.AddSeconds(take.StartSeconds).ToLocalTime();
        string name = Token.Replace(template, m =>
        {
            var fmt = m.Groups["fmt"].Success ? m.Groups["fmt"].Value : null;
            return m.Groups["name"].Value.ToLowerInvariant() switch
            {
                "date" => takeStart.ToString(fmt ?? "yyyyMMdd", CultureInfo.InvariantCulture),
                "time" => takeStart.ToString(fmt ?? "HHmmss", CultureInfo.InvariantCulture),
                "source" => Sanitize(source.Name),
                "take" => take.Number.ToString(fmt ?? "00", CultureInfo.InvariantCulture),
                "index" => globalIndex.ToString(fmt ?? "000", CultureInfo.InvariantCulture),
                "scene" => Sanitize(take.Scene ?? ""),
                "label" => Sanitize(take.Label ?? ""),
                "start" => TimeSpan.FromSeconds(take.StartSeconds).ToString(fmt ?? @"hh\hmm\mss\s", CultureInfo.InvariantCulture),
                "ext" => extension.TrimStart('.'),
                _ => "",
            };
        });
        name = Regex.Replace(name, "_{2,}", "_").Trim('_', ' ', '.');
        if (name.Length == 0) name = $"take_{take.Number:00}";
        return name + (extension.StartsWith('.') ? extension : "." + extension);
    }

    public static string Sanitize(string s)
    {
        var chars = s.Select(c => Invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars).Trim();
    }
}
