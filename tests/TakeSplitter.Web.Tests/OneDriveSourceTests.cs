using System.Net;
using System.Text;
using System.Text.Json;
using TakeSplitter.Web.Graph;
using Xunit;

public class OneDriveSourceTests
{
    private sealed class Drive : HttpMessageHandler
    {
        public Dictionary<string, (object Meta, byte[]? Bytes)> Items { get; } = new();
        public Dictionary<string, List<string>> Children { get; } = new();
        public List<string> Uploaded { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) => Task.FromResult(Handle(req));
        private HttpResponseMessage Handle(HttpRequestMessage req)
        {
            var path = req.RequestUri!.AbsolutePath;
            string J(object o) => JsonSerializer.Serialize(o);
            HttpResponseMessage Ok(string s, HttpStatusCode c = HttpStatusCode.OK) => new(c) { Content = new StringContent(s, Encoding.UTF8, "application/json") };
            if (path.StartsWith("/dl/")) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Items[path[4..]].Bytes!) };
            if (path.Contains("/content")) { var id = path.Split('/')[4].Split(':')[0]; var name = path.Split(":/")[1].Split(":")[0]; Uploaded.Add(name); return Ok(J(new { id = "up-" + name, name, parentReference = new { path = "/drive/root:/Footage/Takes" } }), HttpStatusCode.Created); }
            var m = System.Text.RegularExpressions.Regex.Match(path, @"/me/drive/(root|items/([^/:]+))(/children)?");
            var itemId = m.Groups[1].Value == "root" ? "root" : m.Groups[2].Value;
            if (m.Groups[3].Success) return Ok(J(new { value = Children.GetValueOrDefault(itemId, new()).Select(c => Items[c].Meta) }));
            if (Items.TryGetValue(itemId, out var it)) return Ok(J(it.Meta));
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        }
    }

    private static object File_(string id, string name, byte[] bytes, string parent) => new Dictionary<string, object>
    {
        ["id"] = id, ["name"] = name, ["size"] = bytes.Length, ["lastModifiedDateTime"] = "2024-05-01T10:00:00Z", ["file"] = new { mimeType = name.EndsWith(".txt") ? "text/plain" : "video/mp4" },
        ["parentReference"] = new { path = "/drive/root:" + parent }, ["@microsoft.graph.downloadUrl"] = "https://dl.example/dl/" + id,
    };
    private static object Folder(string id, string name, string parent) => new { id, name, size = 0, lastModifiedDateTime = "2024-05-01T10:00:00Z", folder = new { childCount = 1 }, parentReference = new { path = "/drive/root:" + parent } };

    [Fact]
    public async Task Lists_recursively_skips_the_output_folder_downloads_once_and_uploads()
    {
        var drive = new Drive();
        drive.Items["f"] = (Folder("f", "Footage", ""), null);
        drive.Items["d1"] = (Folder("d1", "Day 1", "/Footage"), null);
        drive.Items["takes"] = (Folder("takes", "Takes", "/Footage"), null);
        drive.Items["v1"] = (File_("v1", "00001.MTS", new byte[] { 1, 2, 3, 4 }, "/Footage/Day 1"), new byte[] { 1, 2, 3, 4 });
        drive.Items["v2"] = (File_("v2", "notes.txt", new byte[] { 9 }, "/Footage"), new byte[] { 9 });
        drive.Items["v3"] = (File_("v3", "old.mp4", new byte[] { 5 }, "/Footage/Takes"), new byte[] { 5 });
        drive.Children["f"] = new() { "d1", "takes", "v2" }; drive.Children["d1"] = new() { "v1" }; drive.Children["takes"] = new() { "v3" };

        var dir = Path.Combine(Path.GetTempPath(), "ts-ods-" + Guid.NewGuid().ToString("N")[..6]);
        var graph = new GraphClient(new HttpClient(drive), _ => Task.FromResult("t"), "https://graph.example/v1.0");
        var source = new OneDriveSource(graph, dir);
        source.ExcludeFolderIds.Add("takes");

        var files = await source.ListAsync("f");
        var only = Assert.Single(files);
        Assert.Equal("/Footage/Day 1/00001.MTS", only.Path); Assert.Equal("v1", only.RemoteId); Assert.Equal(4, only.SizeBytes);

        var local1 = await source.GetReadablePathAsync(only);
        var local2 = await source.GetReadablePathAsync(only);
        Assert.Equal(local1, local2);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(local1));
        Assert.EndsWith(Path.Combine("footage", "Footage", "Day 1", "00001.MTS"), local1);

        var outFile = Path.Combine(dir, "out.mp4"); File.WriteAllBytes(outFile, new byte[] { 7, 7 });
        var stored = await source.StoreOutputAsync(outFile, "takes", "T01.mp4");
        Assert.Equal("onedrive:/Footage/Takes/T01.mp4", stored);
        Assert.Equal("T01.mp4", Path.GetFileName(stored));
        Assert.Contains("T01.mp4", drive.Uploaded);
        Assert.False(File.Exists(outFile));

        source.DeleteDownloads();
        Assert.False(File.Exists(local1));
        Directory.Delete(dir, true);
    }
}
