using System.Globalization;

namespace TakeSplitter.Export;

/// <summary>SMPTE timecode arithmetic, good enough to shift a clip's start timecode by an offset.</summary>
public static class Timecode
{
    public static string? Shift(string? timecode, double offsetSeconds, double frameRate)
    {
        if (string.IsNullOrWhiteSpace(timecode) || frameRate <= 0) return timecode;
        bool dropFrame = timecode.Contains(';');
        var parts = timecode.Split(':', ';');
        if (parts.Length != 4) return timecode;
        if (!int.TryParse(parts[0], out var h) || !int.TryParse(parts[1], out var m) || !int.TryParse(parts[2], out var s) || !int.TryParse(parts[3], out var f)) return timecode;
        int nominal = (int)Math.Round(frameRate);
        long frames = ((h * 60L + m) * 60 + s) * nominal + f;
        frames += (long)Math.Round(offsetSeconds * frameRate);
        long perDay = 24L * 3600 * nominal;
        frames = ((frames % perDay) + perDay) % perDay;
        int ff = (int)(frames % nominal); long total = frames / nominal;
        int ss = (int)(total % 60); total /= 60;
        int mm = (int)(total % 60); int hh = (int)(total / 60);
        var sep = dropFrame ? ';' : ':';
        return string.Create(CultureInfo.InvariantCulture, $"{hh:00}:{mm:00}:{ss:00}{sep}{ff:00}");
    }
}
