using System.CommandLine;
using System.Globalization;
using TakeSplitter.Export;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Pipeline;
using TakeSplitter.Server;
using TakeSplitter.Sources;

var root = new RootCommand("TakeSplitter: split raw camcorder recordings into one file per take.");

// ---- analyze ----
var inputArg = new Argument<string>("input", "Folder or file to scan (a card's PRIVATE/AVCHD folder, a OneDrive sync folder, ...)");
var projectOpt = new Option<string?>(new[] { "--project", "-o" }, "Project file to write (default: <input name>.takes.json in the current directory)");
var presetOpt = new Option<string>("--preset", () => "narrative", $"Detection preset: {string.Join(", ", Preset.Names)}");
var noProxyOpt = new Option<bool>("--no-proxy", "Skip building review proxies (faster; the review page cannot play video)");
var forceOpt = new Option<bool>("--force", "Ignore cached features and proxies and re-analyze everything");
var cacheDirOpt = new Option<string?>("--cache-dir", "Where to keep features and proxies (default: .takesplitter-cache next to the project)");
var strictCloudOpt = new Option<bool>("--refuse-cloud-placeholders", "Fail instead of warning when files are OneDrive online-only placeholders");
var analyze = new Command("analyze", "Scan footage, extract features, detect take boundaries and write a project file") { inputArg, projectOpt, presetOpt, noProxyOpt, forceOpt, cacheDirOpt, strictCloudOpt };
analyze.SetHandler(async context =>
{
    var input = context.ParseResult.GetValueForArgument(inputArg);
    var projectPath = context.ParseResult.GetValueForOption(projectOpt) ?? DefaultProjectPath(input);
    var preset = Preset.ByName(context.ParseResult.GetValueForOption(presetOpt)!);
    var ct = context.GetCancellationToken();
    var tools = RequireTools();
    var analyzer = new Analyzer(tools, new LocalFolderSource());
    if (context.ParseResult.GetValueForOption(cacheDirOpt) is { } cacheDir && !File.Exists(projectPath))
    {
        var p = new Project { CacheDir = Path.GetFullPath(cacheDir) };
        ProjectStore.Save(p, projectPath);
    }
    var options = new AnalyzerOptions
    {
        BuildProxy = !context.ParseResult.GetValueForOption(noProxyOpt),
        Force = context.ParseResult.GetValueForOption(forceOpt),
        RefuseCloudPlaceholders = context.ParseResult.GetValueForOption(strictCloudOpt),
    };
    var progress = new Progress<AnalysisProgress>(p =>
    {
        var pct = p.Fraction is { } f ? $" {f * 100,3:0}%" : "";
        var who = p.SourceName != null ? $" {p.SourceName}" : "";
        var msg = p.Message != null ? $"  {p.Message}" : "";
        Console.Error.WriteLine($"[{p.Stage,-11}]{who}{pct}{msg}");
    });
    var sw = System.Diagnostics.Stopwatch.StartNew();
    var project = await analyzer.AnalyzeAsync(input, preset, projectPath, options, progress, ct);
    Console.Error.WriteLine($"Analyzed {project.Sources.Count} recording(s), {project.Takes.Count} take(s) in {sw.Elapsed:mm\\:ss}. Project: {projectPath}");
    PrintTakes(project, json: false);
    Console.Error.WriteLine($"Next: takesplit review \"{projectPath}\"   or   takesplit export \"{projectPath}\" --out ./takes");
});

// ---- takes ----
var projectArg = new Argument<string>("project", "Project file written by analyze");
var jsonOpt = new Option<bool>("--json", "Print as JSON");
var takes = new Command("takes", "List the takes in a project") { projectArg, jsonOpt };
takes.SetHandler((string projectPath, bool json) => PrintTakes(ProjectStore.Load(projectPath), json), projectArg, jsonOpt);

// ---- resegment ----
var allOpt = new Option<bool>("--all", "Also replace takes you already confirmed or rejected");
var resegment = new Command("resegment", "Re-run detection from cached features with another preset, without decoding again") { projectArg, presetOpt, allOpt };
resegment.SetHandler((string projectPath, string presetName, bool all) =>
{
    var project = Analyzer.Resegment(ProjectStore.Load(projectPath), projectPath, Preset.ByName(presetName), keepReviewed: !all);
    PrintTakes(project, json: false);
}, projectArg, presetOpt, allOpt);

// ---- export ----
var outOpt = new Option<string>(new[] { "--out", "-d" }, "Output folder") { IsRequired = true };
var modeOpt = new Option<string>("--mode", () => "copy", "copy (lossless, keyframe-snapped) or reencode (frame accurate, slow)");
var handlesOpt = new Option<double>("--handles", () => 2.0, "Seconds kept before and after each take");
var nameOpt = new Option<string>("--name", () => NameTemplate.Default, "File name template; tokens {date} {time} {source} {take} {scene} {label} {start} {index}");
var containerOpt = new Option<string>("--container", () => "mp4", "Output container extension: mp4, mov, mkv, ts");
var includeRejectedOpt = new Option<bool>("--include-rejected", "Export rejected takes too");
var overwriteOpt = new Option<bool>("--overwrite", "Replace files that already exist");
var export = new Command("export", "Cut every take into its own file and write takes.csv / takes.json") { projectArg, outOpt, modeOpt, handlesOpt, nameOpt, containerOpt, includeRejectedOpt, overwriteOpt };
export.SetHandler(async context =>
{
    var r = context.ParseResult;
    var projectPath = r.GetValueForArgument(projectArg);
    var project = ProjectStore.Load(projectPath);
    var modeText = r.GetValueForOption(modeOpt)!;
    var options = new ExportOptions
    {
        OutputDir = Path.GetFullPath(r.GetValueForOption(outOpt)!),
        Mode = modeText.Equals("reencode", StringComparison.OrdinalIgnoreCase) ? CutMode.Reencode : CutMode.Copy,
        HandleSeconds = r.GetValueForOption(handlesOpt),
        NameTemplate = r.GetValueForOption(nameOpt)!,
        Container = r.GetValueForOption(containerOpt)!.TrimStart('.'),
        IncludeRejected = r.GetValueForOption(includeRejectedOpt),
        Overwrite = r.GetValueForOption(overwriteOpt),
    };
    var tools = RequireTools();
    var exporter = new Exporter(tools, new LocalFolderSource());
    var progress = new Progress<ExportProgress>(p => Console.Error.WriteLine($"[{p.Done + 1}/{p.Total}] {p.Message}"));
    var results = await exporter.ExportAsync(project, options, progress, context.GetCancellationToken());
    ProjectStore.Save(project, projectPath);
    int ok = results.Count(x => x.Error == null), failed = results.Count(x => x.Error != null);
    foreach (var f in results.Where(x => x.Error != null)) Console.Error.WriteLine($"  ! {Path.GetFileName(f.OutputPath)}: {f.Error}");
    Console.Error.WriteLine($"Exported {ok} take(s){(failed > 0 ? $", {failed} skipped or failed" : "")} to {options.OutputDir}");
    context.ExitCode = failed > 0 && ok == 0 ? 1 : 0;
});

// ---- review ----
var portOpt = new Option<int>("--port", () => 5123, "Local port for the review page");
var noOpenOpt = new Option<bool>("--no-open", "Do not open the browser");
var review = new Command("review", "Open the local review page to adjust, confirm and export takes") { projectArg, portOpt, noOpenOpt };
review.SetHandler(async (string projectPath, int port, bool noOpen, System.CommandLine.Invocation.InvocationContext ctx) =>
{
    RequireTools();
    await ReviewServer.RunAsync(Path.GetFullPath(projectPath), port, openBrowser: !noOpen, ctx.GetCancellationToken());
}, projectArg, portOpt, noOpenOpt, new InvocationContextBinder());

// ---- doctor ----
var doctor = new Command("doctor", "Check that ffmpeg and ffprobe can be found");
doctor.SetHandler(async () =>
{
    var tools = new FfmpegTools();
    Console.WriteLine($"ffmpeg : {tools.FfmpegPath}");
    Console.WriteLine($"ffprobe: {tools.FfprobePath}");
    try
    {
        var v = await FfmpegTools.RunAsync(tools.FfmpegPath, new[] { "-version" }, CancellationToken.None);
        Console.WriteLine(v.StdOut.Split('\n')[0]);
        var enc = await FfmpegTools.RunAsync(tools.FfmpegPath, new[] { "-hide_banner", "-encoders" }, CancellationToken.None);
        Console.WriteLine($"libx264: {(enc.StdOut.Contains(" libx264 ") ? "yes" : "NO (proxies and re-encode export will fail)")}");
        Console.WriteLine($"aac    : {(enc.StdOut.Contains(" aac ") ? "yes" : "NO")}");
    }
    catch (Exception ex) { Console.WriteLine("ffmpeg is not runnable: " + ex.Message); Console.WriteLine("Install ffmpeg and put it on PATH, or set TAKESPLIT_FFMPEG / TAKESPLIT_FFPROBE."); }
});

root.AddCommand(analyze); root.AddCommand(takes); root.AddCommand(resegment); root.AddCommand(export); root.AddCommand(review); root.AddCommand(doctor);
return await root.InvokeAsync(args);

static string DefaultProjectPath(string input)
{
    var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(input)));
    if (string.IsNullOrEmpty(name)) name = "footage";
    name = Path.GetFileNameWithoutExtension(name);
    return Path.Combine(Environment.CurrentDirectory, name + ".takes.json");
}

static FfmpegTools RequireTools()
{
    var tools = new FfmpegTools();
    if (!tools.IsAvailable())
        throw new InvalidOperationException("ffmpeg/ffprobe not found. Install ffmpeg and put it on PATH, or set TAKESPLIT_FFMPEG and TAKESPLIT_FFPROBE. Run 'takesplit doctor'.");
    return tools;
}

static void PrintTakes(Project project, bool json)
{
    if (json)
    {
        Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(project.Takes, ProjectStore.JsonOptions));
        return;
    }
    foreach (var source in project.Sources)
    {
        var list = project.TakesOf(source.Id).ToList();
        Console.WriteLine($"{source.Name}  {Fmt(source.DurationSeconds)}  {source.Width}x{source.Height} {source.FrameRate:0.##}fps {source.VideoCodec}/{source.AudioCodec}{(source.IsSpanned ? $"  ({source.Files.Count} spanned files)" : "")}");
        foreach (var t in list)
            Console.WriteLine($"  T{t.Number:00}  {Fmt(t.StartSeconds)} - {Fmt(t.EndSeconds)}  ({Fmt(t.DurationSeconds)})  conf {t.Confidence:0.00}  {string.Join("+", t.Signals),-18} {t.Status.ToString().ToLowerInvariant()}{(t.Label != null ? "  " + t.Label : "")}");
    }
}

static string Fmt(double s) => TimeSpan.FromSeconds(s).ToString(s >= 3600 ? @"h\:mm\:ss\.f" : @"mm\:ss\.f", CultureInfo.InvariantCulture);

sealed class InvocationContextBinder : System.CommandLine.Binding.BinderBase<System.CommandLine.Invocation.InvocationContext>
{
    protected override System.CommandLine.Invocation.InvocationContext GetBoundValue(System.CommandLine.Binding.BindingContext bindingContext)
        => (System.CommandLine.Invocation.InvocationContext)bindingContext.GetService(typeof(System.CommandLine.Invocation.InvocationContext))!;
}
