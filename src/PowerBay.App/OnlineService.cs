using System.Collections.Concurrent;
using PowerBay.Library;
using PowerBay.Playback;
using PowerBay.Streaming;

namespace PowerBay.App;

public enum SearchSource { Local, Spotify, Tidal, YouTube }

public sealed record SearchSourceOption(SearchSource Source, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Orquesta reproducción directa desde sidecars (Spotify/TIDAL) con fallback automático a yt-dlp,
/// búsquedas por fuente y descarga de carátulas remotas.
/// </summary>
public sealed class OnlineService : IStreamSource
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly ConcurrentDictionary<string, RemoteTrack> _known = new();
    private readonly Func<string?> _ytdlpPath;
    private readonly AccountsViewModel _accounts;
    private YtDlp? _yt;
    private StreamResolver? _resolver;

    public OnlineService(Func<string?> configuredYtDlpPath, AccountsViewModel accounts)
    {
        _ytdlpPath = configuredYtDlpPath;
        _accounts = accounts;
        accounts.Spotify.OnConnectedSuccess = () => _resolver?.MarkServiceUp("spotify");
        accounts.Tidal.OnConnectedSuccess = () => _resolver?.MarkServiceUp("tidal");
    }

    private YtDlp Tool => _yt ??= new YtDlp(YtDlp.Find(_ytdlpPath()) ?? throw new YtDlpException(
        Loc.T("No encontré yt-dlp. Ponelo en la carpeta «tools» junto a PowerBay.exe (o en el PATH) y volvé a intentar.")));

    public StreamResolver Resolver
    {
        get
        {
            if (_resolver is not null) return _resolver;
            var r = new StreamResolver(() => Tool, _accounts.DirectResolvers);
            r.FallbackActivated += (svc, reason) =>
                StatusNotice?.Invoke(Loc.F("{0}: reproducción directa no disponible ({1}). Usando YouTube.", StreamFormat.ServiceLabel(svc), reason));
            return _resolver = r;
        }
    }

    public event Action<string>? StatusNotice;

    public bool Available => YtDlp.Find(_ytdlpPath()) is not null;

    // ---- IStreamSource ----
    public bool IsRemote(string path) => RemoteTrack.ParseUri(path) is not null;

    public bool TryGetReady(string path, out string url, out string? headers)
    {
        url = ""; headers = null;
        if (Lookup(path) is not { } t || _resolver is null || !_resolver.TryGetCached(t, out var s)) return false;
        url = s.Url;
        headers = string.IsNullOrWhiteSpace(s.Headers) ? null : s.Headers;
        return true;
    }

    public ResolvedStream? TryGetStream(string path) =>
        Lookup(path) is { } t && _resolver is not null && _resolver.TryGetCached(t, out var s) ? s : null;

    public async Task EnsureAsync(string path) =>
        await Resolver.ResolveAsync(Lookup(path) ?? throw new YtDlpException(Loc.T("pista en línea desconocida")));

    private RemoteTrack? Lookup(string path) =>
        RemoteTrack.ParseUri(path) is var (svc, id) && _known.TryGetValue($"{svc}:{id}", out var t) ? t : null;

    // ---- búsqueda por fuente ----
    public async Task<SearchResults> SearchAsync(SearchSource source, string query, SearchFilter filter, CancellationToken ct = default)
    {
        if (source == SearchSource.YouTube)
        {
            if (filter != SearchFilter.Tracks) return SearchResults.Empty;
            var found = await Tool.SearchAsync(query, 15, ct);
            var tracks = new List<RemoteTrack>();
            foreach (var c in found)
            {
                if (c.DurationMs <= 0) continue;
                var t = new RemoteTrack("yt", c.Id, c.Title, c.Channel.Replace(" - Topic", "", StringComparison.OrdinalIgnoreCase), null, c.DurationMs, null, $"https://i.ytimg.com/vi/{c.Id}/hqdefault.jpg");
                _known[t.Key] = t;
                tracks.Add(t);
            }
            return new SearchResults(tracks, [], [], []);
        }

        var svcId = source == SearchSource.Spotify ? "spotify" : "tidal";
        var svc = _accounts.ServiceOf(svcId) ?? throw new ServiceException(Loc.T("Servicio no disponible."));
        if (!svc.SignedIn) throw new ServiceException(Loc.F("Conectá tu cuenta de {0} en Menú ▸ Cuentas para buscar aquí.", svc.Name));
        var res = await svc.SearchAsync(query, filter, ct);
        foreach (var t in res.Tracks) _known[t.Key] = t;
        return res;
    }

    public async Task<IReadOnlyList<TrackRow>> AlbumTracksAsync(RemoteAlbum album, CancellationToken ct = default)
    {
        var svc = _accounts.ServiceOf(album.Service) ?? throw new ServiceException(Loc.T("Servicio no disponible."));
        var list = await svc.AlbumTracksAsync(album.Id, ct);
        return list.Select(Register).ToList();
    }

    public async Task<IReadOnlyList<TrackRow>> ArtistTracksAsync(RemoteArtist artist, CancellationToken ct = default)
    {
        var svc = _accounts.ServiceOf(artist.Service) ?? throw new ServiceException(Loc.T("Servicio no disponible."));
        var list = await svc.ArtistTracksAsync(artist.Id, ct);
        return list.Select(Register).ToList();
    }

    public async Task<IReadOnlyList<TrackRow>> PlaylistTracksAsync(RemotePlaylist playlist, CancellationToken ct = default)
    {
        var svc = _accounts.ServiceOf(playlist.Service) ?? throw new ServiceException(Loc.T("Servicio no disponible."));
        var list = await svc.ListTracksAsync(playlist.Id, ct);
        return list.Select(Register).ToList();
    }

    /// <summary>Hace conocida una pista remota (para poder resolverla) y devuelve la fila que entra en la cola.</summary>
    public TrackRow Register(RemoteTrack t)
    {
        _known[t.Key] = t;
        return new TrackRow(0, t.Uri, t.Title, t.Artist, t.Album, null, null, null, null, null, t.DurationMs, t.Service, 0, null, 2, null, 0, null, 0, 0, 0, 0, null, null, null, null);
    }

    /// <summary>Carátula de una pista remota, o null.</summary>
    public async Task<byte[]?> CoverAsync(string path)
    {
        if (Lookup(path)?.CoverUrl is not { } u) return null;
        try { return await Http.GetByteArrayAsync(u); } catch { return null; }
    }
}
