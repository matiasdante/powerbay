using System.Collections.Concurrent;

namespace PowerBay.Streaming;

/// <summary>
/// De una pista remota (Spotify/TIDAL/YouTube) a un stream reproducible:
/// 1) Si existe un resolver directo (sidecar) para el servicio, lo intenta primero (10 s de margen).
/// 2) Si falla o tarda, marca ese servicio caído durante 5 minutos, notifica y cae a yt-dlp (+ <see cref="StreamMatcher"/>).
/// </summary>
public sealed class StreamResolver
{
    public static readonly TimeSpan DefaultDirectTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(5);

    private readonly Func<YtDlp> _ytdlpFactory;
    private readonly Dictionary<string, IDirectStreamResolver> _direct = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeSpan _directTimeout;
    private readonly TimeSpan _cooldown;
    private readonly TimeProvider _time;

    private readonly ConcurrentDictionary<string, string> _videoOf = new();             // clave de pista -> id del video elegido
    private readonly ConcurrentDictionary<string, ResolvedStream> _urls = new();
    private readonly ConcurrentDictionary<string, Task<ResolvedStream>> _inflight = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _downUntil = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _gate = new(2);                                        // como mucho 2 resoluciones a la vez

    public StreamResolver(
        YtDlp ytdlp,
        IEnumerable<IDirectStreamResolver>? directResolvers = null,
        TimeSpan? directTimeout = null,
        TimeSpan? failureCooldown = null,
        TimeProvider? time = null)
        : this(() => ytdlp, directResolvers, directTimeout, failureCooldown, time)
    {
    }

    public StreamResolver(
        Func<YtDlp> ytdlpFactory,
        IEnumerable<IDirectStreamResolver>? directResolvers = null,
        TimeSpan? directTimeout = null,
        TimeSpan? failureCooldown = null,
        TimeProvider? time = null)
    {
        _ytdlpFactory = ytdlpFactory;
        _directTimeout = directTimeout ?? DefaultDirectTimeout;
        _cooldown = failureCooldown ?? DefaultCooldown;
        _time = time ?? TimeProvider.System;
        if (directResolvers is not null)
            foreach (var r in directResolvers)
                _direct[r.ServiceId] = r;
    }

    public void RegisterDirect(IDirectStreamResolver resolver) => _direct[resolver.ServiceId] = resolver;

    /// <summary>Mapas pista -> video guardados por la app en otra sesión.</summary>
    public void Remember(string trackKey, string videoId) => _videoOf[trackKey] = videoId;
    public IReadOnlyDictionary<string, string> Matches => _videoOf;
    public event Action<string, string>? MatchFound;         // (trackKey, videoId): para persistir
    public event Action<string, string>? FallbackActivated;  // (serviceId, reason): para avisar en barra de estado

    public bool IsServiceDown(string service) =>
        _downUntil.TryGetValue(service, out var until) && _time.GetUtcNow() < until;

    public void MarkServiceUp(string service)
    {
        _downUntil.TryRemove(service, out _);
        // Al reconectar un servicio, las URLs de fallback en caché de ese servicio no deben tapar el audio directo.
        foreach (var kv in _urls)
            if (kv.Key.StartsWith(service + ":", StringComparison.OrdinalIgnoreCase) && kv.Value.IsFallback)
                _urls.TryRemove(kv.Key, out _);
    }

    public bool TryGetCached(RemoteTrack t, out ResolvedStream stream)
    {
        if (_urls.TryGetValue(t.Key, out var s) && s.Fresh) { stream = s; return true; }
        stream = null!; return false;
    }

    public Task<ResolvedStream> ResolveAsync(RemoteTrack t, CancellationToken ct = default)
    {
        if (TryGetCached(t, out var hit)) return Task.FromResult(hit);
        return _inflight.GetOrAdd(t.Key, _ => Run(t, ct));   // dos pedidos de la misma pista comparten el trabajo
    }

    private async Task<ResolvedStream> Run(RemoteTrack t, CancellationToken ct)
    {
        try
        {
            await _gate.WaitAsync(ct);
            try
            {
                if (_direct.TryGetValue(t.Service, out var direct) && direct.IsReady && !IsServiceDown(t.Service))
                {
                    try
                    {
                        using var directCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        directCts.CancelAfter(_directTimeout);
                        var ds = await direct.ResolveDirectAsync(t, directCts.Token);
                        _urls[t.Key] = ds;
                        return ds;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _downUntil[t.Service] = _time.GetUtcNow() + _cooldown;
                        var reason = ex is OperationCanceledException
                            ? $"tiempo agotado ({(int)_directTimeout.TotalSeconds} s)"
                            : ex.Message;
                        FallbackActivated?.Invoke(t.Service, reason);
                    }
                }

                var ytdlp = _ytdlpFactory();
                if (t.Service == "yt") _videoOf[t.Key] = t.Id;   // ya es un video de YouTube: no hay nada que buscar
                if (!_videoOf.TryGetValue(t.Key, out var vid))
                {
                    vid = await FindVideo(ytdlp, t, ct) ?? throw new YtDlpException($"No encontré audio para «{t.Artist} – {t.Title}».");
                    _videoOf[t.Key] = vid;
                    MatchFound?.Invoke(t.Key, vid);
                }
                ResolvedStream s;
                try { s = await ytdlp.ResolveAsync(vid, ct); }
                catch (YtDlpException) when (_videoOf.TryRemove(t.Key, out _))
                {   // el video pudo borrarse: una búsqueda nueva antes de rendirse
                    vid = await FindVideo(ytdlp, t, ct) ?? throw new YtDlpException($"No encontré audio para «{t.Artist} – {t.Title}».");
                    _videoOf[t.Key] = vid; MatchFound?.Invoke(t.Key, vid);
                    s = await ytdlp.ResolveAsync(vid, ct);
                }
                var tagged = s with
                {
                    Provider = t.Service == "yt" ? "yt" : $"{t.Service}:yt",
                    IsFallback = t.Service != "yt",
                };
                _urls[t.Key] = tagged;
                return tagged;
            }
            finally { _gate.Release(); }
        }
        finally { _inflight.TryRemove(t.Key, out _); }
    }

    private static async Task<string?> FindVideo(YtDlp ytdlp, RemoteTrack t, CancellationToken ct)
    {
        // 1.º "artista título" (suele traer el canal "Artista - Topic"); 2.º con "topic" por si el primero no tiene versión oficial.
        foreach (var q in new[] { $"{t.PrimaryArtist} {t.Title}", $"{t.PrimaryArtist} {t.Title} topic" })
        {
            var found = await ytdlp.SearchAsync(q, 10, ct);
            if (StreamMatcher.Best(t, found) is { } best) return best.Id;
        }
        return null;
    }
}
