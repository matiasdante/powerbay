using System.Text;
using System.Text.Json;

namespace PowerBay.Streaming;

/// <summary>
/// Cliente de Spotify sobre el sidecar <c>pb-spotify</c> (librespot + Web API):
/// botón «Conectar con Spotify», búsqueda tipada, listas, audio Ogg Vorbis directo y letras sincronizadas.
/// </summary>
public sealed class SpotifyApi : IMusicService, IDirectStreamResolver, IDisposable
{
    private readonly SidecarApiClient _api;
    private string? _sessionJson;
    private string _user = "";
    private string _tier = "unknown";

    public SpotifyApi(ISidecarTransport transport) => _api = new SidecarApiClient(transport, "spotify");
    public SpotifyApi(Func<string?>? configuredExePath = null)
        : this(new LazySidecarTransport("pb-spotify", configuredExePath)) { }

    public string Name => "Spotify";
    public string Id => "spotify";
    string IDirectStreamResolver.ServiceId => "spotify";
    public bool SignedIn => !string.IsNullOrEmpty(_sessionJson);
    public bool IsReady => SignedIn && _api.Transport.IsAvailable && !string.Equals(_tier, "free", StringComparison.OrdinalIgnoreCase);
    public string User => _user;
    public string Tier => _tier;

    /// <summary>Se dispara cuando hay un JSON de sesión nuevo para guardar cifrado en <c>settings</c> (null = sesión cerrada).</summary>
    public event Action<string?>? SessionChanged;

    public Task<string> SignInAsync(Action<string> openBrowser, CancellationToken ct = default) =>
        WaitOAuthAsync("/auth/start", null, openBrowser, ct);

    public Task<string> SignInWebApiAsync(string clientId, Action<string> openBrowser, CancellationToken ct = default) =>
        WaitOAuthAsync("/auth/web/start", new { clientId }, openBrowser, ct);

    private async Task<string> WaitOAuthAsync(string startPath, object? payload, Action<string> openBrowser, CancellationToken ct)
    {
        using var start = await _api.PostJsonAsync(startPath, payload, ct);
        var url = SidecarApiClient.Str(start.RootElement, "authUrl") ?? throw new ServiceException("pb-spotify no devolvió authUrl.");
        openBrowser(url);

        var deadline = DateTimeOffset.UtcNow.AddMinutes(4);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromMilliseconds(900), ct);
            using var st = await _api.GetJsonAsync("/auth/status", ct);
            var r = st.RootElement;
            var status = SidecarApiClient.Str(r, "status") ?? "pending";
            if (status == "pending") continue;
            if (status == "error") throw new ServiceException(SidecarApiClient.Str(r, "error") ?? "Spotify rechazó el inicio de sesión.");
            if (status == "ok" && r.TryGetProperty("session", out var sess))
            {
                _sessionJson = sess.GetRawText();
                _user = SidecarApiClient.Str(r, "user") ?? "usuario de Spotify";
                _tier = SidecarApiClient.Str(r, "tier") ?? "unknown";
                SessionChanged?.Invoke(_sessionJson);
                return _user;
            }
        }
        throw new ServiceException("Se venció el tiempo esperando la autorización de Spotify.");
    }

    public async Task<string> RestoreAsync(string sessionJson, CancellationToken ct = default)
    {
        using var content = new StringContent(sessionJson, Encoding.UTF8, "application/json");
        using var res = await _api.Transport.SendAsync(HttpMethod.Post, "/auth/restore", content, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
        {
            _sessionJson = null; _user = ""; _tier = "unknown";
            SessionChanged?.Invoke(null);
            throw new ServiceException(SidecarApiClient.ExtractError(body, (int)res.StatusCode));
        }
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        _user = SidecarApiClient.Str(r, "user") ?? "usuario de Spotify";
        _tier = SidecarApiClient.Str(r, "tier") ?? "unknown";
        _sessionJson = r.TryGetProperty("session", out var sess) ? sess.GetRawText() : sessionJson;
        if (_sessionJson != sessionJson) SessionChanged?.Invoke(_sessionJson);
        return _user;
    }

    public async Task SignOutAsync(CancellationToken ct = default)
    {
        _sessionJson = null; _user = ""; _tier = "unknown";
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
            listId == "liked" ? "/library/tracks" : $"/playlists/{Uri.EscapeDataString(listId)}/tracks", offset, limit), offset, limit, ct);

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

    public async Task SyncConnectAsync(string action, string? trackId = null, long positionMs = 0, CancellationToken ct = default)
    {
        if (!SignedIn || !_api.Transport.IsRunning) return;
        try
        {
            using var _ = await _api.PostJsonAsync("/connect/sync", new { action, trackId, positionMs = (uint)Math.Max(0, positionMs) }, ct);
        }
        catch { }
    }

    public async Task<IReadOnlyList<ConnectRemoteEvent>> PollConnectEventsAsync(CancellationToken ct = default)
    {
        if (!SignedIn || !_api.Transport.IsRunning) return [];
        try
        {
            using var doc = await _api.GetJsonAsync("/connect/events", ct);
            var list = new List<ConnectRemoteEvent>();
            if (!doc.RootElement.TryGetProperty("events", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array) return list;
            foreach (var e in arr.EnumerateArray())
            {
                var kind = SidecarApiClient.Str(e, "kind") ?? "";
                var pos = SidecarApiClient.Int(e, "positionMs") ?? 0;
                RemoteTrack? track = null;
                if (e.TryGetProperty("track", out var tr) && tr.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    if (SidecarApiClient.Str(tr, "id") is { } id && SidecarApiClient.Str(tr, "title") is { } title)
                    {
                        track = new RemoteTrack("spotify", id, title, SidecarApiClient.Str(tr, "artist") ?? "",
                            SidecarApiClient.Str(tr, "album"), SidecarApiClient.Long(tr, "durationMs") ?? 0,
                            SidecarApiClient.Str(tr, "isrc"), SidecarApiClient.Str(tr, "coverUrl"));
                    }
                }
                list.Add(new ConnectRemoteEvent(kind, track, pos));
            }
            return list;
        }
        catch { return []; }
    }

    public void Dispose() => _api.Transport.Dispose();
}

public sealed record ConnectRemoteEvent(string Kind, RemoteTrack? Track, int PositionMs);
