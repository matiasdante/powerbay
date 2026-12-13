using System.Text;
using System.Text.Json;

namespace PowerBay.Streaming;

/// <summary>
/// Cliente de YouTube Music sobre el sidecar <c>pb-youtube</c> (InnerTube + WebView2/cookies):
/// login con Google, búsqueda tipada (canciones/álbumes/artistas/listas), biblioteca, creación de playlists,
/// letras y audio directo Opus/AAC.
/// </summary>
public sealed class YouTubeApi : IMusicService, IDirectStreamResolver, IDisposable
{
    private readonly SidecarApiClient _api;
    private string? _sessionJson;
    private string _user = "";

    public YouTubeApi(ISidecarTransport transport) => _api = new SidecarApiClient(transport, "yt");
    public YouTubeApi(Func<string?>? configuredExePath = null)
        : this(new LazySidecarTransport("pb-youtube", configuredExePath)) { }

    public string Name => "YouTube Music";
    public string Id => "yt";
    string IDirectStreamResolver.ServiceId => "yt";
    public bool SignedIn => !string.IsNullOrEmpty(_sessionJson);
    public bool IsReady => _api.Transport.IsAvailable;
    public string User => _user;
    public string? CookiesBrowser => null;
    public string? CookiesFile => null;

    public event Action<string?>? SessionChanged;

    public async Task<string> SignInAsync(CancellationToken ct = default)
    {
        using var _ = await _api.PostJsonAsync("/auth/start", null, ct);
        var deadline = DateTimeOffset.UtcNow.AddMinutes(4);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(700), ct);
            using var st = await _api.GetJsonAsync("/auth/status", ct);
            var r = st.RootElement;
            var status = SidecarApiClient.Str(r, "status") ?? "pending";
            if (status == "pending") continue;
            if (status == "error") throw new ServiceException(SidecarApiClient.Str(r, "error") ?? "No se pudo iniciar sesión en YouTube Music.");
            if (status == "ok" && r.TryGetProperty("session", out var sess))
            {
                _sessionJson = sess.GetRawText();
                _user = SidecarApiClient.Str(r, "user") ?? "YouTube Music";
                SessionChanged?.Invoke(_sessionJson);
                return _user;
            }
        }
        throw new ServiceException("Se venció el tiempo esperando el inicio de sesión en YouTube Music.");
    }

    public async Task<string> SignInWithCookiesAsync(string cookiesText, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cookiesText))
            throw new ServiceException("El archivo cookies.txt está vacío.");
        using var doc = await _api.PostJsonAsync("/auth/cookies", new { cookies = cookiesText }, ct);
        var r = doc.RootElement;
        _user = SidecarApiClient.Str(r, "user") ?? "YouTube Music";
        _sessionJson = r.TryGetProperty("session", out var sess) ? sess.GetRawText() : null;
        if (string.IsNullOrEmpty(_sessionJson))
            throw new ServiceException("pb-youtube no devolvió la sesión.");
        SessionChanged?.Invoke(_sessionJson);
        return _user;
    }

    public async Task<string> RestoreAsync(string sessionJson, CancellationToken ct = default)
    {
        // Ignorar sesiones viejas del formato yt-dlp (sin objeto "cookies")
        try
        {
            using var probe = JsonDocument.Parse(sessionJson);
            if (!probe.RootElement.TryGetProperty("cookies", out var c) || c.ValueKind != JsonValueKind.Object)
                throw new ServiceException("Volvé a conectar YouTube Music con Google.");
        }
        catch (JsonException)
        {
            throw new ServiceException("Sesión de YouTube Music inválida.");
        }

        using var content = new StringContent(sessionJson, Encoding.UTF8, "application/json");
        using var res = await _api.Transport.SendAsync(HttpMethod.Post, "/auth/restore", content, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            _sessionJson = null; _user = "";
            SessionChanged?.Invoke(null);
            throw new ServiceException(SidecarApiClient.ExtractError(body, (int)res.StatusCode));
        }
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        _user = SidecarApiClient.Str(r, "user") ?? "YouTube Music";
        _sessionJson = r.TryGetProperty("session", out var sess) ? sess.GetRawText() : sessionJson;
        if (_sessionJson != sessionJson) SessionChanged?.Invoke(_sessionJson);
        return _user;
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        _sessionJson = null; _user = "";
        SessionChanged?.Invoke(null);
        if (_api.Transport.IsRunning)
        {
            try { using var _ = await _api.PostJsonAsync("/auth/logout", null, ct); } catch { }
        }
    }

    public Task<SearchResults> SearchAsync(string query, SearchFilter filter = SearchFilter.Tracks, CancellationToken ct = default) =>
        _api.SearchAsync(query, filter, ct);

    public Task<IReadOnlyList<RemoteList>> ListsAsync(CancellationToken ct = default) =>
        _api.ListsAsync(ct);

    public Task<RemoteList> CreatePlaylistAsync(string name, CancellationToken ct = default) =>
        _api.CreatePlaylistAsync(name, ct);

    public Task AddTracksToPlaylistAsync(string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct = default) =>
        _api.AddTracksToPlaylistAsync(playlistId, trackIds, ct);

    public Task<IReadOnlyList<RemoteAlbum>> SavedAlbumsAsync(CancellationToken ct = default) =>
        _api.SavedAlbumsAsync(ct);

    public Task<IReadOnlyList<RemoteArtist>> SavedArtistsAsync(CancellationToken ct = default) =>
        _api.SavedArtistsAsync(ct);

    public async Task<IReadOnlyList<RemoteTrack>> ListTracksAsync(string listId, CancellationToken ct = default) =>
        (await ListTracksPageAsync(listId, 0, 50, ct)).Tracks;

    public Task<TrackPage> ListTracksPageAsync(string listId, int offset = 0, int limit = 50, CancellationToken ct = default) =>
        _api.TrackPageFromAsync(SidecarApiClient.PagedEndpoint(
            listId is "liked" or "LM" ? "/library/tracks" : $"/playlists/{Uri.EscapeDataString(listId)}/tracks", offset, limit), offset, limit, ct);

    public async Task<IReadOnlyList<RemoteTrack>> AlbumTracksAsync(string albumId, CancellationToken ct = default) =>
        (await AlbumTracksPageAsync(albumId, 0, 50, ct)).Tracks;

    public Task<TrackPage> AlbumTracksPageAsync(string albumId, int offset = 0, int limit = 50, CancellationToken ct = default) =>
        _api.TrackPageFromAsync(SidecarApiClient.PagedEndpoint(
            $"/albums/{Uri.EscapeDataString(albumId)}/tracks", offset, limit), offset, limit, ct);

    public Task<IReadOnlyList<RemoteTrack>> ArtistTracksAsync(string artistId, CancellationToken ct = default) =>
        _api.TracksFromAsync($"/artists/{Uri.EscapeDataString(artistId)}/tracks", ct);

    public Task<RemoteLyrics?> LyricsAsync(string trackId, CancellationToken ct = default) =>
        _api.LyricsAsync(trackId, ct);

    public Task<ResolvedStream> ResolveDirectAsync(RemoteTrack track, CancellationToken ct = default) =>
        _api.ResolveDirectAsync(track, ct);

    public void Dispose() => _api.Transport.Dispose();
}
