using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TakeSplitter.Web.Graph;
using Xunit;

public class GraphClientTests
{
    /// <summary>Scripted HTTP handler: records every request and answers from a queue or a function.</summary>
    private sealed class FakeHandler : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? ContentRange, byte[]? Body, string? Auth)> Requests { get; } = new();
        public Func<HttpRequestMessage, byte[]?, HttpResponseMessage> Respond { get; set; } = (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(ct);
            Requests.Add((request.Method, request.RequestUri!.ToString(), request.Content?.Headers.ContentRange?.ToString(), body, request.Headers.Authorization?.ToString()));
            return Respond(request, body);
        }
    }

    private static HttpResponseMessage Json(object o, HttpStatusCode code = HttpStatusCode.OK) => new(code) { Content = new StringContent(JsonSerializer.Serialize(o), Encoding.UTF8, "application/json") };
    private static object Item(string id, string name, long size = 0, bool folder = false, string parent = "/drive/root:/Footage") => folder
        ? new { id, name, size, lastModifiedDateTime = "2024-05-01T10:00:00Z", folder = new { childCount = 2 }, parentReference = new { path = parent } }
        : new { id, name, size, lastModifiedDateTime = "2024-05-01T10:00:00Z", file = new { mimeType = "video/mp4" }, video = new { duration = 61000 }, parentReference = new { path = parent }, webUrl = "https://1drv.example/" + name };

    [Fact]
    public void ParseItem_reads_path_folder_video_and_duration()
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(Item("i1", "00001.MTS", 123, parent: "/drive/root:/Footage/Day%201")));
        var item = GraphClient.ParseItem(doc.RootElement);
        Assert.Equal("/Footage/Day 1/00001.MTS", item.Path);
        Assert.True(item.IsVideo); Assert.False(item.IsFolder); Assert.Equal(61, item.DurationSeconds); Assert.Equal(123, item.Size);
        using var rootDoc = JsonDocument.Parse("""{"id":"root","name":"root","folder":{"childCount":1},"parentReference":{"path":"/drive/root:"}}""");
        Assert.Equal("/", GraphClient.ParseItem(rootDoc.RootElement).ParentPath);
    }

    [Fact]
    public async Task ListChildren_follows_paging_and_sends_bearer_token()
    {
        var handler = new FakeHandler();
        handler.Respond = (req, _) => req.RequestUri!.Query.Contains("skip")
            ? Json(new { value = new[] { Item("c", "c.mp4") } })
            : Json(new { value = new object[] { Item("a", "a.mp4"), Item("b", "Day 2", folder: true) }, __nextLink = "x" }).Also(r => r.Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, object> { ["value"] = new object[] { Item("a", "a.mp4"), Item("b", "Day 2", folder: true) }, ["@odata.nextLink"] = "https://graph.example/v1.0/me/drive/items/f/children?$skip=2" }), Encoding.UTF8, "application/json"));
        var graph = new GraphClient(new HttpClient(handler), _ => Task.FromResult("tok"), "https://graph.example/v1.0");
        var items = await graph.ListChildrenAsync("f", CancellationToken.None);
        Assert.Equal(new[] { "a.mp4", "Day 2", "c.mp4" }, items.Select(i => i.Name));
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, r => Assert.Equal("Bearer tok", r.Auth));
        Assert.StartsWith("https://graph.example/v1.0/me/drive/items/f/children", handler.Requests[0].Url);
    }

    [Fact]
    public async Task Upload_large_file_uses_session_with_10MiB_chunks_and_correct_ranges()
    {
        var size = (int)(GraphClient.UploadChunkBytes * 2 + 12345);
        var tmp = Path.GetTempFileName();
        File.WriteAllBytes(tmp, Enumerable.Range(0, size).Select(i => (byte)i).ToArray());
        var handler = new FakeHandler();
        var received = new MemoryStream();
        handler.Respond = (req, body) =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("createUploadSession")) return Json(new { uploadUrl = "https://upload.example/session1" });
            if (req.RequestUri.Host == "upload.example")
            {
                received.Write(body!);
                var cr = req.Content!.Headers.ContentRange!;
                return cr.To == size - 1 ? Json(Item("new", "out.mp4", size), HttpStatusCode.Created) : new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{}") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var graph = new GraphClient(new HttpClient(handler), _ => Task.FromResult("tok"), "https://graph.example/v1.0");
        var item = await graph.UploadAsync("folder", "out.mp4", tmp, null, CancellationToken.None);
        Assert.Equal("new", item.Id);
        var puts = handler.Requests.Where(r => r.Method == HttpMethod.Put).ToList();
        Assert.Equal(3, puts.Count);
        Assert.Equal($"bytes 0-{GraphClient.UploadChunkBytes - 1}/{size}", puts[0].ContentRange);
        Assert.Equal($"bytes {2 * GraphClient.UploadChunkBytes}-{size - 1}/{size}", puts[2].ContentRange);
        Assert.Null(puts[0].Auth); // upload URLs are pre-authenticated
        Assert.Equal(File.ReadAllBytes(tmp), received.ToArray());
        Assert.Contains("@microsoft.graph.conflictBehavior", Encoding.UTF8.GetString(handler.Requests[0].Body!));
        File.Delete(tmp);
    }

    [Fact]
    public async Task Download_resumes_a_partial_file_with_a_range_request()
    {
        var data = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
        var dir = Path.Combine(Path.GetTempPath(), "ts-dl-" + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(dir);
        var local = Path.Combine(dir, "clip.mp4");
        File.WriteAllBytes(local + ".part", data[..2000]);
        var handler = new FakeHandler();
        handler.Respond = (req, _) =>
        {
            if (req.RequestUri!.Host == "graph.example") return Json(new Dictionary<string, object> { ["id"] = "i", ["name"] = "clip.mp4", ["size"] = data.Length, ["file"] = new { }, ["parentReference"] = new { path = "/drive/root:" }, ["@microsoft.graph.downloadUrl"] = "https://dl.example/clip" });
            var from = (int)(req.Headers.Range?.Ranges.First().From ?? 0);
            var res = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = new ByteArrayContent(data, from, data.Length - from) };
            return res;
        };
        var graph = new GraphClient(new HttpClient(handler), _ => Task.FromResult("tok"), "https://graph.example/v1.0");
        await graph.DownloadAsync("i", local, null, CancellationToken.None);
        Assert.Equal(data, File.ReadAllBytes(local));
        var dl = handler.Requests.Single(r => r.Url.StartsWith("https://dl.example"));
        Assert.Null(dl.Auth);
        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task EnsureFolder_returns_existing_or_creates()
    {
        var handler = new FakeHandler();
        bool exists = false;
        handler.Respond = (req, _) =>
        {
            if (req.Method == HttpMethod.Get) return exists ? Json(Item("t", "Takes", folder: true)) : Json(new { error = new { code = "itemNotFound", message = "nope" } }, HttpStatusCode.NotFound);
            exists = true; return Json(Item("t", "Takes", folder: true), HttpStatusCode.Created);
        };
        var graph = new GraphClient(new HttpClient(handler), _ => Task.FromResult("tok"), "https://graph.example/v1.0");
        var created = await graph.EnsureFolderAsync("parent", "Takes", CancellationToken.None);
        var again = await graph.EnsureFolderAsync("parent", "Takes", CancellationToken.None);
        Assert.Equal("t", created.Id); Assert.Equal("t", again.Id);
        Assert.Equal(1, handler.Requests.Count(r => r.Method == HttpMethod.Post));
        Assert.Contains("/me/drive/items/parent:/Takes:", handler.Requests[0].Url);
    }

    [Fact]
    public async Task Errors_surface_the_graph_message()
    {
        var handler = new FakeHandler { Respond = (_, _) => Json(new { error = new { code = "accessDenied", message = "Access denied" } }, HttpStatusCode.Forbidden) };
        var graph = new GraphClient(new HttpClient(handler), _ => Task.FromResult("tok"), "https://graph.example/v1.0");
        var ex = await Assert.ThrowsAsync<GraphException>(() => graph.GetItemAsync("x", CancellationToken.None));
        Assert.Equal(HttpStatusCode.Forbidden, ex.Status); Assert.Contains("Access denied", ex.Message);
    }

    [Fact]
    public async Task Download_falls_back_to_content_endpoint_when_item_has_no_downloadUrl()
    {
        var data = new byte[5000];
        new Random(2).NextBytes(data);
        string? contentAuth = null; string? range = null;
        var handler = new FakeHandler();
        handler.Respond = (req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/content"))
            {
                contentAuth = req.Headers.Authorization?.ToString(); range = req.Headers.Range?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            }
            return Json(new Dictionary<string, object> { ["id"] = "i", ["name"] = "clip.mp4", ["size"] = data.Length, ["file"] = new { }, ["parentReference"] = new { path = "/drive/root:" } });
        };
        var client = new GraphClient(new HttpClient(handler), _ => Task.FromResult("tok"), "https://graph.example/v1.0");
        var dir = Path.Combine(Path.GetTempPath(), "ts-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
        var local = Path.Combine(dir, "clip.mp4");
        await client.DownloadAsync("i", local, null, CancellationToken.None);
        Assert.Equal(data, await File.ReadAllBytesAsync(local));
        Assert.Equal("Bearer tok", contentAuth);
        Assert.Null(range);
        Directory.Delete(dir, true);
    }
}

internal static class Ext { public static T Also<T>(this T t, Action<T> a) { a(t); return t; }
}
