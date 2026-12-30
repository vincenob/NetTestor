using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Distributed;

namespace TakeSplitter.Web.Auth;

/// <summary>
/// A tiny IDistributedCache over files, for the MSAL token cache: one file per key under a folder on
/// the data share, so sign-in tokens survive a container restart. Entries are written encrypted by
/// Microsoft.Identity.Web (Encrypt = true) with the DataProtection keys kept on the same share.
/// </summary>
public sealed class FileDistributedCache : IDistributedCache
{
    private readonly string _dir;
    public FileDistributedCache(string dir) { _dir = dir; Directory.CreateDirectory(dir); }

    private string PathFor(string key) => Path.Combine(_dir, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant() + ".bin");

    public byte[]? Get(string key)
    {
        var path = PathFor(key);
        if (!File.Exists(path)) return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < 8) return null;
            long expires = BitConverter.ToInt64(bytes, 0);
            if (expires > 0 && expires < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) { Remove(key); return null; }
            return bytes[8..];
        }
        catch (IOException) { return null; }
    }

    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => Task.FromResult(Get(key));

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
        long expires = 0;
        if (options.AbsoluteExpiration is { } abs) expires = abs.ToUnixTimeSeconds();
        else if (options.AbsoluteExpirationRelativeToNow is { } rel) expires = DateTimeOffset.UtcNow.Add(rel).ToUnixTimeSeconds();
        else if (options.SlidingExpiration is { } sliding) expires = DateTimeOffset.UtcNow.Add(sliding).ToUnixTimeSeconds();
        var bytes = new byte[8 + value.Length];
        BitConverter.TryWriteBytes(bytes.AsSpan(0, 8), expires);
        value.CopyTo(bytes, 8);
        var path = PathFor(key);
        File.WriteAllBytes(path + ".tmp", bytes);
        File.Move(path + ".tmp", path, true);
    }

    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) { Set(key, value, options); return Task.CompletedTask; }

    public void Refresh(string key) { }
    public Task RefreshAsync(string key, CancellationToken token = default) => Task.CompletedTask;

    public void Remove(string key) { try { File.Delete(PathFor(key)); } catch (IOException) { } }
    public Task RemoveAsync(string key, CancellationToken token = default) { Remove(key); return Task.CompletedTask; }
}
