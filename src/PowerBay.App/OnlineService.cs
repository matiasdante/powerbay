using System.Collections.Concurrent;
using PowerBay.Library;
using PowerBay.Playback;
using PowerBay.Streaming;

namespace PowerBay.App;

public enum SearchSource { All, Local, Spotify, Tidal, YouTube }

public sealed record TrackRowPage(IReadOnlyList<TrackRow> Tracks, int Total, int Offset, int Limit, bool HasMore);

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
        accounts.YouTube.OnConnectedSuccess = () => _resolver?.MarkServiceUp("yt");
    }

    private YtDlp Tool
    {
        get
        {
            var t = _yt ??= new YtDlp(YtDlp.Find(_ytdlpPath()) ?? throw new YtDlpException(
                Loc.T("No encontré yt-dlp. Ponelo en la carpeta «tools» junto a PowerBay.exe (o en el PATH) y volvé a intentar.")));
            t.CookiesBrowser = _accounts.YouTube.Api.CookiesBrowser;
            t.CookiesFile = _accounts.YouTube.Api.CookiesFile;
            return t;
        }
    }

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

    public RemoteTrack? LookupTrack(string path) => Lookup(path);

    private RemoteTrack? Lookup(string path) =>
        RemoteTrack.ParseUri(path) is var (svc, id) && _known.TryGetValue($"{svc}:{id}", out var t) ? t : null;

    // ---- búsqueda por fuente (con fallback automático a yt-dlp ante errores en cualquier servicio) ----
    public async Task<SearchResults> SearchAsync(SearchSource source, string query, SearchFilter filter, CancellationToken ct = default)
    {
        if (source == SearchSource.All)
            return await SearchAllAsync(query, filter, ct);
        if (source == SearchSource.YouTube)
            return await SearchYouTubeAsync(query, filter, ct);
        if (source == SearchSource.Local)
            return SearchResults.Empty;

        var svcId = source == SearchSource.Spotify ? "spotify" : "tidal";
        var svc = _accounts.ServiceOf(svcId) ?? throw new ServiceException(Loc.T("Servicio no disponible."));
        if (!svc.SignedIn) throw new ServiceException(Loc.F("Conectá tu cuenta de {0} en Menú ▸ Cuentas para buscar aquí.", svc.Name));
        try
        {
            var res = await svc.SearchAsync(query, filter, ct);
            foreach (var t in res.Tracks) _known[t.Key] = t;
            return res;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (filter == SearchFilter.Tracks && Available)
        {
            StatusNotice?.Invoke(Loc.F("{0}: búsqueda no disponible ({1}). Usando yt-dlp.", svc.Name, ErrorLocalizer.Format(ex.Message)));
            return await SearchYouTubeViaYtDlpAsync(query, filter, ct);
        }
    }

    private async Task<SearchResults> SearchAllAsync(string query, SearchFilter filter, CancellationToken ct)
    {
        var tasks = new List<Task<(SearchResults? Result, string? Error)>>();
        foreach (var svc in new[] { _accounts.ServiceOf("spotify"), _accounts.ServiceOf("tidal") })
        {
            if (svc is { SignedIn: true })
                tasks.Add(TrySearchAsync(() => svc.SearchAsync(query, filter, ct)));
        }
        if (_accounts.YouTube.Api.IsReady || (filter == SearchFilter.Tracks && Available))
            tasks.Add(TrySearchAsync(() => SearchYouTubeAsync(query, filter, ct)));

        if (tasks.Count == 0) return SearchResults.Empty;
        var results = await Task.WhenAll(tasks);
        var ok = results.Where(x => x.Result is not null).Select(x => x.Result!).ToList();
        if (ok.Count == 0)
        {
            if (filter == SearchFilter.Tracks && Available)
            {
                try { return await SearchYouTubeViaYtDlpAsync(query, filter, ct); }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
            var err = results.FirstOrDefault(x => x.Error is not null).Error;
            if (err is not null) throw new ServiceException(err);
            return SearchResults.Empty;
        }
        foreach (var r in ok)
            foreach (var t in r.Tracks) _known[t.Key] = t;
        return new SearchResults(
            Interleave(ok.Select(r => r.Tracks)),
            Interleave(ok.Select(r => r.Albums)),
            Interleave(ok.Select(r => r.Artists)),
            Interleave(ok.Select(r => r.Playlists)));
    }

    private static async Task<(SearchResults? Result, string? Error)> TrySearchAsync(Func<Task<SearchResults>> work)
    {
        try { return (await work(), null); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { return (null, ex.Message); }
    }

    private static IReadOnlyList<T> Interleave<T>(IEnumerable<IReadOnlyList<T>> lists)
    {
        var arr = lists.Where(l => l.Count > 0).ToList();
        if (arr.Count == 0) return [];
        if (arr.Count == 1) return arr[0];
        var max = arr.Max(l => l.Count);
        var merged = new List<T>(arr.Sum(l => l.Count));
        for (int i = 0; i < max; i++)
            foreach (var l in arr)
                if (i < l.Count) merged.Add(l[i]);
        return merged;
    }

    private async Task<SearchResults> SearchYouTubeAsync(string query, SearchFilter filter, CancellationToken ct)
    {
        if (_accounts.YouTube.Api.IsReady)
        {
            try
            {
                var res = await _accounts.YouTube.Api.SearchAsync(query, filter, ct);
                foreach (var t in res.Tracks) _known[t.Key] = t;
                return res;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (filter == SearchFilter.Tracks && Available)
            {
                StatusNotice?.Invoke(Loc.F("{0}: búsqueda no disponible ({1}). Usando yt-dlp.", "YouTube Music", ErrorLocalizer.Format(ex.Message)));
            }
        }
        return await SearchYouTubeViaYtDlpAsync(query, filter, ct);
    }

    private async Task<SearchResults> SearchYouTubeViaYtDlpAsync(string query, SearchFilter filter, CancellationToken ct)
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

    public async Task<TrackRowPage> AlbumTracksPageAsync(RemoteAlbum album, int offset = 0, int limit = 50, CancellationToken ct = default)
    {
        var svc = _accounts.ServiceOf(album.Service) ?? throw new ServiceException(Loc.T("Servicio no disponible."));
        var page = await svc.AlbumTracksPageAsync(album.Id, offset, limit, ct);
        return new TrackRowPage(page.Tracks.Select(Register).ToList(), page.Total, page.Offset, page.Limit, page.HasMore);
    }

    public async Task<IReadOnlyList<TrackRow>> AlbumTracksAsync(RemoteAlbum album, CancellationToken ct = default) =>
        (await AlbumTracksPageAsync(album, 0, 50, ct)).Tracks;

    public async Task<IReadOnlyList<TrackRow>> ArtistTracksAsync(RemoteArtist artist, CancellationToken ct = default)
    {
        var svc = _accounts.ServiceOf(artist.Service) ?? throw new ServiceException(Loc.T("Servicio no disponible."));
        var list = await svc.ArtistTracksAsync(artist.Id, ct);
        return list.Select(Register).ToList();
    }

    public async Task<TrackRowPage> PlaylistTracksPageAsync(RemotePlaylist playlist, int offset = 0, int limit = 50, CancellationToken ct = default)
    {
        var svc = _accounts.ServiceOf(playlist.Service) ?? throw new ServiceException(Loc.T("Servicio no disponible."));
        var page = await svc.ListTracksPageAsync(playlist.Id, offset, limit, ct);
        return new TrackRowPage(page.Tracks.Select(Register).ToList(), page.Total, page.Offset, page.Limit, page.HasMore);
    }

    public async Task<IReadOnlyList<TrackRow>> PlaylistTracksAsync(RemotePlaylist playlist, CancellationToken ct = default) =>
        (await PlaylistTracksPageAsync(playlist, 0, 50, ct)).Tracks;

    /// <summary>Hace conocida una pista remota (para poder resolverla) y devuelve la fila que entra en la cola.</summary>
    public TrackRow Register(RemoteTrack t)
    {
        _known[t.Key] = t;
        return new TrackRow(0, t.Uri, t.Title, t.Artist, t.Album, null, null, null, null, null, t.DurationMs, t.Service, 0, null, 2, null, 0, null, 0, 0, 0, 0, null, null, null, null);
    }

    /// <summary>Carátula de una pista remota, o null.</summary>
    public Task<byte[]?> CoverAsync(string path) =>
        Lookup(path)?.CoverUrl is { } u ? CoverUrlAsync(u) : Task.FromResult<byte[]?>(null);

    public async Task<byte[]?> CoverUrlAsync(string url)
    {
        try { return await Http.GetByteArrayAsync(url); } catch { return null; }
    }
}
