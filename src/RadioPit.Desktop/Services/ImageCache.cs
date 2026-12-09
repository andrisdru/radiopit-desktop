using Avalonia.Media.Imaging;
using RadioPit.Core;
using RadioPit.Core.Security;

namespace RadioPit.Desktop.Services;

/// <summary>
/// Logos and cover art. Downloads go through the guarded client (http/https only, no private
/// addresses, every redirect checked — docs ch. 5 "The same applies to iconUrl"). Memory + disk cache.
/// </summary>
public sealed class ImageCache(HttpClient untrusted, string diskDir)
{
    const int MaxBytes = 3 * 1024 * 1024;
    readonly Dictionary<string, WeakReference<Bitmap>> _mem = new();
    readonly Dictionary<string, Task<Bitmap?>> _inflight = new();
    readonly HashSet<string> _failed = new();
    readonly SemaphoreSlim _parallel = new(6);

    public Task<Bitmap?> GetAsync(string? url, int decodeWidth = 256)
    {
        if (string.IsNullOrWhiteSpace(url) || !UrlGuard.TryParse(url, out var uri)) return Task.FromResult<Bitmap?>(null);
        var key = $"{decodeWidth}|{uri.AbsoluteUri}";
        lock (_mem)
        {
            if (_failed.Contains(uri.AbsoluteUri)) return Task.FromResult<Bitmap?>(null);
            if (_mem.TryGetValue(key, out var wr) && wr.TryGetTarget(out var bmp)) return Task.FromResult<Bitmap?>(bmp);
            if (_inflight.TryGetValue(key, out var t)) return t;
            var task = LoadAsync(uri, key, decodeWidth);
            _inflight[key] = task;
            return task;
        }
    }

    async Task<Bitmap?> LoadAsync(Uri uri, string key, int width)
    {
        try
        {
            var bytes = await ReadDiskOrNetAsync(uri);
            if (bytes is null) { lock (_mem) _failed.Add(uri.AbsoluteUri); return null; }
            using var ms = new MemoryStream(bytes);
            Bitmap bmp;
            try { bmp = Bitmap.DecodeToWidth(ms, width, BitmapInterpolationMode.HighQuality); }
            catch { lock (_mem) _failed.Add(uri.AbsoluteUri); return null; } // e.g. .ico/.svg: placeholder
            lock (_mem) _mem[key] = new WeakReference<Bitmap>(bmp);
            return bmp;
        }
        finally { lock (_mem) _inflight.Remove(key); }
    }

    async Task<byte[]?> ReadDiskOrNetAsync(Uri uri)
    {
        var file = Path.Combine(diskDir, Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(uri.AbsoluteUri))));
        try { if (File.Exists(file) && File.GetLastWriteTimeUtc(file) > DateTime.UtcNow.AddDays(-14)) return await File.ReadAllBytesAsync(file); } catch { }
        await _parallel.WaitAsync();
        try
        {
            using var resp = await untrusted.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.Content.Headers.ContentLength > MaxBytes) return null;
            await using var s = await resp.Content.ReadAsStreamAsync();
            using var ms = new MemoryStream();
            var buf = new byte[81920]; int n;
            while ((n = await s.ReadAsync(buf)) > 0) { ms.Write(buf, 0, n); if (ms.Length > MaxBytes) return null; }
            var bytes = ms.ToArray();
            try { Directory.CreateDirectory(diskDir); await File.WriteAllBytesAsync(file, bytes); } catch { }
            return bytes;
        }
        catch (Exception e) { Log.Info($"image {uri.Host}: {e.GetType().Name}"); return null; }
        finally { _parallel.Release(); }
    }
}
