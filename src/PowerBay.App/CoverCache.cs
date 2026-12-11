using System.Collections.Concurrent;
using Avalonia.Media.Imaging;
using PowerBay.Library;

namespace PowerBay.App;

/// <summary>Miniaturas de portada por álbum (o por carpeta si no hay álbum), cargadas en segundo plano y guardadas en memoria.</summary>
public static class CoverCache
{
    private const int Max = 600;
    private static readonly ConcurrentDictionary<string, Task<Bitmap?>> Cache = new();

    /// <summary>Quien sabe bajar la portada de pistas en línea (la app lo asigna al crear el modelo de vista).</summary>
    public static Func<string, Task<byte[]?>>? RemoteCover;
    public static Func<string, Task<byte[]?>>? RemoteCoverUrl;

    public static Task<Bitmap?> GetUrlAsync(string url)
    {
        if (string.IsNullOrWhiteSpace(url) || RemoteCoverUrl is not { } rcu) return Task.FromResult<Bitmap?>(null);
        if (Cache.Count > Max) Cache.Clear();
        return Cache.GetOrAdd("u" + url, _ => Task.Run(async () =>
        {
            try { return await rcu(url) is { } b ? Bitmap.DecodeToWidth(new MemoryStream(b), 160) : null; } catch { return null; }
        }));
    }

    public static Task<Bitmap?> GetAsync(TrackRow t)
    {
        if (t.Id <= 0 && RemoteCover is { } rc)
            return Cache.GetOrAdd("r" + t.Path, _ => Task.Run(async () =>
            {
                try { return await rc(t.Path) is { } b ? Bitmap.DecodeToWidth(new MemoryStream(b), 128) : null; } catch { return null; }
            }));
        var key = t.AlbumId is { } a ? "a" + a : "d" + Path.GetDirectoryName(t.Path);
        if (Cache.Count > Max) Cache.Clear();
        return Cache.GetOrAdd(key, _ => Task.Run(() =>
        {
            try
            {
                var bytes = CoverArt.Load(t.Path);
                return bytes is null ? null : Bitmap.DecodeToWidth(new MemoryStream(bytes), 128);
            }
            catch { return null; }
        }));
    }
}
