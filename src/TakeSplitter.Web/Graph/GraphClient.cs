using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace TakeSplitter.Web.Graph;

public sealed record DriveItem(
    string Id, string Name, long Size, DateTimeOffset Modified, bool IsFolder, int ChildCount, bool IsVideo,
    double? DurationSeconds, string ParentPath, string? WebUrl, string? DownloadUrl, string? ETag)
{
    /// <summary>Path as the user sees it in OneDrive, e.g. "/Footage/Day 1/00001.MTS".</summary>
    public bool IsRoot => Name.Length == 0;
    public string Path => IsRoot ? "/" : ParentPath == "/" ? "/" + Name : ParentPath + "/" + Name;
}

public sealed class GraphException : Exception
{
    public HttpStatusCode Status { get; }
    public GraphException(HttpStatusCode status, string message) : base($"Graph {(int)status}: {message}") => Status = status;
}

/// <summary>
/// A small Microsoft Graph client for OneDrive: list, download, create folders, upload large files.
/// Uses plain HttpClient so the surface stays readable and testable against a fake server.
/// </summary>
public sealed class GraphClient
{
    public const long UploadChunkBytes = 32 * 327_680; // 10 MiB, a multiple of 320 KiB as Graph requires
    public const long SimpleUploadMaxBytes = 4 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly Func<CancellationToken, Task<string>> _getToken;
    private readonly string _base;

    public GraphClient(HttpClient http, Func<CancellationToken, Task<string>> getToken, string? baseUrl = null)
    {
        _http = http;
        _getToken = getToken;
        _base = (baseUrl ?? "https://graph.microsoft.com/v1.0").TrimEnd('/');
        _http.Timeout = TimeSpan.FromMinutes(30);
    }

    public async Task<(string Name, string? Email)> GetMeAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync("/me?$select=displayName,mail,userPrincipalName", ct);
        var r = doc.RootElement;
        return (Str(r, "displayName") ?? "", Str(r, "mail") ?? Str(r, "userPrincipalName"));
    }

    public async Task<DriveItem> GetItemAsync(string itemId, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(ItemUrl(itemId) + "?$select=" + Select, ct);
        var item = ParseItem(doc.RootElement);
        // The drive root is an item called "root" whose parent reference has no path.
        if (itemId == "root" || (item.Name == "root" && !HasParentPath(doc.RootElement)))
            item = item with { Name = "", ParentPath = "" };
        return item;
    }

    public async Task<List<DriveItem>> ListChildrenAsync(string itemId, CancellationToken ct)
    {
        var items = new List<DriveItem>();
        string? url = ItemUrl(itemId) + "/children?$top=200&$select=" + Select;
        while (url != null)
        {
            ct.ThrowIfCancellationRequested();
            using var doc = await GetJsonAsync(url, ct);
            foreach (var e in doc.RootElement.GetProperty("value").EnumerateArray()) items.Add(ParseItem(e));
            url = Str(doc.RootElement, "@odata.nextLink");
        }
        return items;
    }

    public async Task<DriveItem?> GetChildByNameAsync(string parentId, string name, CancellationToken ct)
    {
        var url = $"{ItemUrl(parentId)}:/{Uri.EscapeDataString(name)}:?$select={Select}";
        using var res = await SendAsync(HttpMethod.Get, url, null, ct, allowNotFound: true);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return ParseItem(doc.RootElement);
    }

    public async Task<DriveItem> EnsureFolderAsync(string parentId, string name, CancellationToken ct)
    {
        var existing = await GetChildByNameAsync(parentId, name, ct);
        if (existing != null)
        {
            if (!existing.IsFolder) throw new InvalidOperationException($"'{name}' exists and is not a folder");
            return existing;
        }
        var body = JsonSerializer.Serialize(new Dictionary<string, object> { ["name"] = name, ["folder"] = new { }, ["@microsoft.graph.conflictBehavior"] = "fail" });
        using var res = await SendAsync(HttpMethod.Post, ItemUrl(parentId) + "/children", new StringContent(body, Encoding.UTF8, "application/json"), ct);
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return ParseItem(doc.RootElement);
    }

    /// <summary>
    /// Downloads an item to a local file through its pre-authenticated download URL, resuming a partial
    /// file with a Range request. The URL is fetched fresh because it expires after about an hour.
    /// </summary>
    public async Task DownloadAsync(string itemId, string localPath, IProgress<long>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        var partial = localPath + ".part";
        Exception? last = null;
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var item = await GetItemAsync(itemId, ct);
                long have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
                if (have >= item.Size && item.Size > 0) { File.Move(partial, localPath, true); progress?.Report(item.Size); return; }

                // The item's pre-authenticated downloadUrl is not always present (personal OneDrive leaves it
                // out for some large files). /content answers with a redirect to the same kind of URL; the
                // bearer is dropped on the cross-host redirect and the Range header is kept.
                using var req = item.DownloadUrl != null
                    ? new HttpRequestMessage(HttpMethod.Get, item.DownloadUrl)
                    : new HttpRequestMessage(HttpMethod.Get, _base + "/me/drive/items/" + Uri.EscapeDataString(itemId) + "/content");
                if (item.DownloadUrl == null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _getToken(ct));
                if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
                using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (have > 0 && res.StatusCode != HttpStatusCode.PartialContent) { have = 0; }
                else if (res.StatusCode != HttpStatusCode.OK && res.StatusCode != HttpStatusCode.PartialContent)
                    throw new GraphException(res.StatusCode, "download failed");

                await using (var file = new FileStream(partial, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                await using (var body = await res.Content.ReadAsStreamAsync(ct))
                {
                    var buffer = new byte[1 << 20];
                    long total = have;
                    int n;
                    while ((n = await body.ReadAsync(buffer, ct)) > 0)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, n), ct);
                        total += n;
                        progress?.Report(total);
                    }
                }
                if (item.Size > 0 && new FileInfo(partial).Length != item.Size)
                    throw new IOException($"download of {item.Name} ended at {new FileInfo(partial).Length} of {item.Size} bytes");
                File.Move(partial, localPath, true);
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or GraphException { Status: >= HttpStatusCode.InternalServerError or HttpStatusCode.TooManyRequests })
            {
                last = ex;
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }
        throw new IOException($"download failed after retries: {last?.Message}", last);
    }

    /// <summary>Uploads a local file into a folder, replacing any file of the same name. Large files go through an upload session.</summary>
    public async Task<DriveItem> UploadAsync(string parentId, string name, string localPath, IProgress<long>? progress, CancellationToken ct)
    {
        var size = new FileInfo(localPath).Length;
        if (size <= SimpleUploadMaxBytes)
        {
            await using var small = File.OpenRead(localPath);
            var content = new StreamContent(small);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            using var res = await SendAsync(HttpMethod.Put, $"{ItemUrl(parentId)}:/{Uri.EscapeDataString(name)}:/content?@microsoft.graph.conflictBehavior=replace", content, ct);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            progress?.Report(size);
            return ParseItem(doc.RootElement);
        }

        var sessionBody = JsonSerializer.Serialize(new { item = new Dictionary<string, object> { ["@microsoft.graph.conflictBehavior"] = "replace", ["name"] = name } });
        string uploadUrl;
        using (var res = await SendAsync(HttpMethod.Post, $"{ItemUrl(parentId)}:/{Uri.EscapeDataString(name)}:/createUploadSession", new StringContent(sessionBody, Encoding.UTF8, "application/json"), ct))
        using (var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct)))
            uploadUrl = Str(doc.RootElement, "uploadUrl") ?? throw new GraphException(HttpStatusCode.BadGateway, "no uploadUrl in session");

        await using var file = File.OpenRead(localPath);
        var buffer = new byte[UploadChunkBytes];
        long offset = 0;
        while (offset < size)
        {
            ct.ThrowIfCancellationRequested();
            int len = (int)Math.Min(UploadChunkBytes, size - offset);
            file.Seek(offset, SeekOrigin.Begin);
            int read = 0; while (read < len) { int n = await file.ReadAsync(buffer.AsMemory(read, len - read), ct); if (n == 0) break; read += n; }

            HttpResponseMessage? res = null;
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                var content = new ByteArrayContent(buffer, 0, read);
                content.Headers.ContentLength = read;
                content.Headers.ContentRange = new ContentRangeHeaderValue(offset, offset + read - 1, size);
                using var req = new HttpRequestMessage(HttpMethod.Put, uploadUrl) { Content = content };
                res = await _http.SendAsync(req, ct);
                if (res.IsSuccessStatusCode) break;
                if ((int)res.StatusCode >= 500 || res.StatusCode == HttpStatusCode.TooManyRequests) { await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct); continue; }
                throw new GraphException(res.StatusCode, await res.Content.ReadAsStringAsync(ct));
            }
            if (res == null || !res.IsSuccessStatusCode) throw new GraphException(res?.StatusCode ?? HttpStatusCode.BadGateway, "chunk upload failed after retries");
            offset += read;
            progress?.Report(offset);
            if (res.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
            {
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                return ParseItem(doc.RootElement);
            }
        }
        throw new GraphException(HttpStatusCode.BadGateway, "upload session ended without an item");
    }

    // ---- internals ----
    private const string Select = "id,name,size,lastModifiedDateTime,folder,file,video,parentReference,webUrl,eTag,@microsoft.graph.downloadUrl";
    private static string ItemUrl(string itemId) => itemId == "root" ? "/me/drive/root" : "/me/drive/items/" + Uri.EscapeDataString(itemId);

    private async Task<JsonDocument> GetJsonAsync(string url, CancellationToken ct)
    {
        using var res = await SendAsync(HttpMethod.Get, url, null, ct);
        return JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, HttpContent? content, CancellationToken ct, bool allowNotFound = false)
    {
        var full = url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : _base + url;
        for (int attempt = 1; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, full) { Content = content };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _getToken(ct));
            var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (res.IsSuccessStatusCode || (allowNotFound && res.StatusCode == HttpStatusCode.NotFound)) return res;
            var body = await res.Content.ReadAsStringAsync(ct);
            res.Dispose();
            bool retry = (res.StatusCode == HttpStatusCode.TooManyRequests || (int)res.StatusCode >= 500) && attempt < 5 && content is not StreamContent;
            if (!retry) throw new GraphException(res.StatusCode, ExtractMessage(body));
            var wait = res.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2 * attempt);
            await Task.Delay(wait, ct);
        }
    }

    private static string ExtractMessage(string body)
    {
        try { using var doc = JsonDocument.Parse(body); return doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? body; }
        catch { return body.Length > 300 ? body[..300] : body; }
    }

    internal static DriveItem ParseItem(JsonElement e)
    {
        var parentPath = "/";
        if (e.TryGetProperty("parentReference", out var pr) && Str(pr, "path") is { } p)
        {
            var idx = p.IndexOf("root:", StringComparison.Ordinal);
            parentPath = idx >= 0 ? Uri.UnescapeDataString(p[(idx + 5)..]) : p;
            if (parentPath.Length == 0) parentPath = "/";
        }
        bool isFolder = e.TryGetProperty("folder", out _);
        int childCount = isFolder && e.GetProperty("folder").TryGetProperty("childCount", out var cc) ? cc.GetInt32() : 0;
        bool isVideo = e.TryGetProperty("video", out var v) || (e.TryGetProperty("file", out var f) && (Str(f, "mimeType")?.StartsWith("video/") ?? false));
        double? duration = e.TryGetProperty("video", out v) && v.TryGetProperty("duration", out var d) && d.TryGetInt64(out var ms) ? ms / 1000.0 : null;
        return new DriveItem(
            e.GetProperty("id").GetString()!, Str(e, "name") ?? "", e.TryGetProperty("size", out var s) ? s.GetInt64() : 0,
            DateTimeOffset.TryParse(Str(e, "lastModifiedDateTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var m) ? m : DateTimeOffset.MinValue,
            isFolder, childCount, isVideo, duration, parentPath, Str(e, "webUrl"), Str(e, "@microsoft.graph.downloadUrl"), Str(e, "eTag"));
    }

    private static bool HasParentPath(JsonElement e) => e.TryGetProperty("parentReference", out var pr) && pr.TryGetProperty("path", out _);

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
