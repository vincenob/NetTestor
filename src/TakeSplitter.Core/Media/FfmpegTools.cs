using System.Diagnostics;
using System.Text;

namespace TakeSplitter.Media;

/// <summary>Locates and runs the ffmpeg and ffprobe binaries.</summary>
public sealed class FfmpegTools
{
    public string FfmpegPath { get; }
    public string FfprobePath { get; }

    public FfmpegTools(string? ffmpegPath = null, string? ffprobePath = null)
    {
        FfmpegPath = ffmpegPath ?? Environment.GetEnvironmentVariable("TAKESPLIT_FFMPEG") ?? FindOnPath("ffmpeg") ?? "ffmpeg";
        FfprobePath = ffprobePath ?? Environment.GetEnvironmentVariable("TAKESPLIT_FFPROBE") ?? FindOnPath("ffprobe") ?? "ffprobe";
    }

    public static string? FindOnPath(string name)
    {
        var exts = OperatingSystem.IsWindows() ? new[] { ".exe", "" } : new[] { "" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var ext in exts)
            {
                var candidate = Path.Combine(dir, name + ext);
                if (File.Exists(candidate)) return candidate;
            }
        return null;
    }

    public bool IsAvailable()
    {
        try { var r = RunAsync(FfprobePath, new[] { "-version" }, CancellationToken.None).GetAwaiter().GetResult(); return r.ExitCode == 0; }
        catch { return false; }
    }

    public sealed record Result(int ExitCode, string StdOut, string StdErr)
    {
        public void EnsureSuccess(string what)
        {
            if (ExitCode != 0) throw new FfmpegException($"{what} failed (exit {ExitCode}): {Tail(StdErr)}");
        }
        private static string Tail(string s) { var lines = s.Split('\n', StringSplitOptions.RemoveEmptyEntries); return string.Join(" | ", lines.TakeLast(4)).Trim(); }
    }

    public Task<Result> FfprobeAsync(IEnumerable<string> args, CancellationToken ct) => RunAsync(FfprobePath, args, ct);
    public Task<Result> FfmpegAsync(IEnumerable<string> args, CancellationToken ct) => RunAsync(FfmpegPath, Prepend(args), ct);

    private static IEnumerable<string> Prepend(IEnumerable<string> args) => new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-y" }.Concat(args);

    public static async Task<Result> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var process = new Process { StartInfo = psi };
        process.Start();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { process.Kill(true); } catch { } throw; }
        return new Result(process.ExitCode, await stdout, await stderr);
    }

    /// <summary>
    /// Runs ffmpeg and streams its stdout to <paramref name="consume"/>. Used for raw frame and PCM extraction
    /// where the output is too large to buffer.
    /// </summary>
    public async Task StreamFfmpegAsync(IEnumerable<string> args, Func<Stream, CancellationToken, Task> consume, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(FfmpegPath) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in Prepend(args)) psi.ArgumentList.Add(a);
        using var process = new Process { StartInfo = psi };
        process.Start();
        var stderr = new StringBuilder();
        var errTask = Task.Run(async () => { string? line; while ((line = await process.StandardError.ReadLineAsync(ct)) != null) stderr.AppendLine(line); }, ct);
        try
        {
            await consume(process.StandardOutput.BaseStream, ct);
            await process.WaitForExitAsync(ct);
            await errTask;
        }
        catch (OperationCanceledException) { try { process.Kill(true); } catch { } throw; }
        if (process.ExitCode != 0) throw new FfmpegException($"ffmpeg exited {process.ExitCode}: {stderr.ToString().Trim()}");
    }
}

public sealed class FfmpegException : Exception
{
    public FfmpegException(string message) : base(message) { }
}
