using System.Text;
using System.Text.Json;

namespace PowerBay.Streaming;

public sealed record TidalDeviceCode(string DeviceCode, string UserCode, string VerificationUri, int ExpiresIn, int Interval);

/// <summary>
/// Cliente de TIDAL sobre el sidecar <c>pb-tidal</c>: OAuth Device Code (estilo cliamp),
/// búsqueda tipada, listas, reproducción directa FLAC/AAC y letras sincronizadas.
/// </summary>
public sealed class TidalApi : IMusicService, IDirectStreamResolver, IDisposable
{
    private readonly SidecarApiClient _api;
    private string? _sessionJson;
    private string _user = "";

    public TidalApi(ISidecarTransport transport) => _api = new SidecarApiClient(transport, "tidal");
    public TidalApi(Func<string?>? configuredExePath = null)
        : this(new LazySidecarTransport("pb-tidal", configuredExePath)) { }

    public string Name => "TIDAL";
    public string Id => "tidal";
    string IDirectStreamResolver.ServiceId => "tidal";
    public bool SignedIn => !string.IsNullOrEmpty(_sessionJson);
    public bool IsReady => SignedIn && _api.Transport.IsAvailable;
    public string User => _user;

    /// <summary>Se dispara cuando hay un JSON de sesión nuevo para guardar cifrado en <c>settings</c> (null = sesión cerrada).</summary>
    public event Action<string?>? SessionChanged;

    public async Task<TidalDeviceCode> StartDeviceAuthAsync(string? clientId = null, string? clientSecret = null, string? redirectUri = null, CancellationToken ct = default)
    {
        using var doc = await _api.PostJsonAsync("/auth/device/start", new { clientId, clientSecret, redirectUri }, ct);
        var r = doc.RootElement;
        return new TidalDeviceCode(
            SidecarApiClient.Str(r, "deviceCode") ?? throw new ServiceException("pb-tidal no devolvió deviceCode."),
            SidecarApiClient.Str(r, "userCode") ?? "",
            SidecarApiClient.Str(r, "verificationUri") ?? "https://link.tidal.com",
            SidecarApiClient.Int(r, "expiresIn") ?? 300,
            Math.Max(1, SidecarApiClient.Int(r, "interval") ?? 5));
    }

    public async Task<string> WaitForDeviceAuthAsync(TidalDeviceCode code, CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(code.ExpiresIn);
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(TimeSpan.FromSeconds(code.Interval), ct);
            using var doc = await _api.PostJsonAsync("/auth/device/poll", new { deviceCode = code.DeviceCode }, ct);
            var r = doc.RootElement;
            var status = SidecarApiClient.Str(r, "status") ?? "pending";
            if (status == "pending") continue;
            if (status == "expired") throw new ServiceException(SidecarApiClient.Str(r, "error") ?? "El código de TIDAL venció.");
            if (status == "ok" && r.TryGetProperty("session", out var sess))
            {
                _sessionJson = sess.GetRawText();
                _user = SidecarApiClient.Str(r, "user") ?? "usuario de TIDAL";
                SessionChanged?.Invoke(_sessionJson);
                return _user;
            }
            throw new ServiceException(SidecarApiClient.Str(r, "error") ?? "No se pudo completar el inicio de sesión en TIDAL.");
        }
        throw new ServiceException("Se venció el tiempo para autorizar TIDAL.");
    }

    public async Task<string> RestoreAsync(string sessionJson, CancellationToken ct = default)
    {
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
        _user = SidecarApiClient.Str(r, "user") ?? "usuario de TIDAL";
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

    public void Dispose() => _api.Transport.Dispose();
}
