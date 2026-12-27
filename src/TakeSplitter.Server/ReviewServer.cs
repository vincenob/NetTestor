using System.Diagnostics;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TakeSplitter.Export;
using TakeSplitter.Media;
using TakeSplitter.Models;
using TakeSplitter.Sources;

namespace TakeSplitter.Server;

/// <summary>
/// The local review server: the review API over one project file plus the embedded page.
/// Runs on the machine that holds the footage; the browser only ever sees proxies and JSON.
/// </summary>
public static class ReviewServer
{
    public static async Task RunAsync(string projectPath, int port, bool openBrowser, CancellationToken ct)
    {
        var state = new ProjectState(projectPath);
        var tools = new FfmpegTools();
        var jobs = new JobRegistry();
        var files = new LocalFolderSource();
        var context = new ReviewContext(state, files, tools, jobs, req => new ExportOptions
        {
            OutputDir = Path.GetFullPath(string.IsNullOrWhiteSpace(req.OutputDir) ? Path.Combine(Path.GetDirectoryName(state.Path)!, "takes") : req.OutputDir),
            Mode = ReviewApi.ParseMode(req.Mode),
            HandleSeconds = req.HandleSeconds ?? 2.0,
            NameTemplate = string.IsNullOrWhiteSpace(req.NameTemplate) ? NameTemplate.Default : req.NameTemplate,
            Container = string.IsNullOrWhiteSpace(req.Container) ? "mp4" : req.Container.TrimStart('.'),
            Overwrite = req.Overwrite ?? false,
            IncludeRejected = req.IncludeRejected ?? false,
        });

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true).SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.ConfigureHttpJsonOptions(o => ReviewApi.ConfigureJson(o.SerializerOptions));
        var app = builder.Build();

        ReviewApi.MapReviewPage(app, "", _ => "/api");
        ReviewApi.MapReviewApi(app.MapGroup("/api"), _ => context);
        app.MapGet("/healthz", () => "ok");

        var url = $"http://127.0.0.1:{port}";
        Console.Error.WriteLine($"TakeSplitter review: {url}   (project: {projectPath})   Ctrl+C to stop");
        if (openBrowser) TryOpenBrowser(url);
        await app.RunAsync(ct);
    }

    private static void TryOpenBrowser(string url)
    {
        try
        {
            if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            else if (OperatingSystem.IsMacOS()) Process.Start("open", url);
            else Process.Start("xdg-open", url);
        }
        catch { /* headless; the URL is printed */ }
    }
}
