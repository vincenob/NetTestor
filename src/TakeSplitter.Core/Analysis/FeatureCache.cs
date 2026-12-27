using System.Security.Cryptography;
using System.Text;
using TakeSplitter.Models;

namespace TakeSplitter.Analysis;

/// <summary>On-disk cache of features and proxies, keyed by the source files' identity.</summary>
public sealed class FeatureCache
{
    public string RootDir { get; }
    public FeatureCache(string rootDir) { RootDir = rootDir; Directory.CreateDirectory(rootDir); }

    public static string KeyFor(IEnumerable<MediaFile> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files) sb.Append(f.Path).Append('|').Append(f.SizeBytes).Append('|').Append(f.ModifiedAt.ToUnixTimeSeconds()).Append('\n');
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    public string DirFor(string key) { var d = Path.Combine(RootDir, key); Directory.CreateDirectory(d); return d; }
    public string FeaturesPath(string key) => Path.Combine(DirFor(key), "features.json");
    public string ProxyPath(string key) => Path.Combine(DirFor(key), "proxy.mp4");
    public bool HasFeatures(string key) => File.Exists(FeaturesPath(key));
    public bool HasProxy(string key) => File.Exists(ProxyPath(key));
}
