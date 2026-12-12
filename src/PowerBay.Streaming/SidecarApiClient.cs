using System.Net;
using System.Text;
using System.Text.Json;

namespace PowerBay.Streaming;

/// <summary>Cliente HTTP común sobre el contrato uniforme de los sidecars (catálogo, búsqueda, listas, audio y letras).</summary>
internal sealed class SidecarApiClient(ISidecarTransport transport, string serviceId)
{
    public ISidecarTransport Transport => transport;

    public async Task<JsonDocument> GetJsonAsync(string pathAndQuery, CancellationToken ct)
    {
        using var res = await transport.SendAsync(HttpMethod.Get, pathAndQuery, null, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new ServiceException(ExtractError(body, (int)res.StatusCode));
        return JsonDocument.Parse(body);
    }

    public async Task<JsonDocument> PostJsonAsync(string pathAndQuery, object? payload, CancellationToken ct)
    {
        var content = payload is null ? null : new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var res = await transport.SendAsync(HttpMethod.Post, pathAndQuery, content, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new ServiceException(ExtractError(body, (int)res.StatusCode));
        return JsonDocument.Parse(body);
    }

    public async Task<SearchResults> SearchAsync(string query, SearchFilter filter, CancellationToken ct)
    {
        var type = filter switch
        {
            SearchFilter.Albums => "albums",
            SearchFilter.Artists => "artists",
            SearchFilter.Playlists => "playlists",
            _ => "tracks",
        };
        using var doc = await GetJsonAsync($"/search?q={Uri.EscapeDataString(query)}&type={type}&limit=25", ct);
        var root = doc.RootElement;
        return new SearchResults(
            ParseTracks(root, "tracks"),
            ParseAlbums(root),
            ParseArtists(root),
            ParsePlaylists(root));
    }

    public async Task<IReadOnlyList<RemoteList>> ListsAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync("/library/playlists", ct);
        var res = new List<RemoteList>();
        if (!doc.RootElement.TryGetProperty("playlists", out var arr) || arr.ValueKind != JsonValueKind.Array) return res;
        foreach (var e in arr.EnumerateArray())
        {
            if (Str(e, "id") is not { } id || Str(e, "name") is not { } name) continue;
            var count = Int(e, "trackCount") ?? Int(e, "count") ?? 0;
            res.Add(new RemoteList(id, name, count, Str(e, "coverUrl")));
        }
        return res;
    }

    public async Task<RemoteList> CreatePlaylistAsync(string name, CancellationToken ct)
    {
        using var doc = await PostJsonAsync("/library/playlists", new { name = name.Trim(), @public = false }, ct);
        var r = doc.RootElement;
        var id = Str(r, "id") ?? throw new ServiceException("El servicio no devolvió el ID de la lista creada.");
        var returnedName = Str(r, "name") ?? name.Trim();
        var count = Int(r, "trackCount") ?? Int(r, "count") ?? 0;
        return new RemoteList(id, returnedName, count, Str(r, "coverUrl"));
    }

    public async Task AddTracksToPlaylistAsync(string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct)
    {
        if (trackIds.Count == 0) return;
        using var _ = await PostJsonAsync($"/playlists/{Uri.EscapeDataString(playlistId)}/tracks", new { trackIds }, ct);
    }

    public async Task<IReadOnlyList<RemoteAlbum>> SavedAlbumsAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync("/library/albums", ct);
        return ParseAlbums(doc.RootElement);
    }

    public async Task<IReadOnlyList<RemoteArtist>> SavedArtistsAsync(CancellationToken ct)
    {
        using var doc = await GetJsonAsync("/library/artists", ct);
        return ParseArtists(doc.RootElement);
    }

    public static string PagedEndpoint(string path, int offset, int limit) =>
        $"{path}?offset={Math.Max(0, offset)}&limit={Math.Clamp(limit, 1, 50)}";

    public async Task<TrackPage> TrackPageFromAsync(string endpoint, int offset, int limit, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(endpoint, ct);
        var root = doc.RootElement;
        var tracks = ParseTracks(root, "tracks");
        var actualOffset = Int(root, "offset") ?? Math.Max(0, offset);
        var actualLimit = Int(root, "limit") ?? Math.Clamp(limit, 1, 50);
        var total = Int(root, "total") ?? (actualOffset + tracks.Count);
        var hasMore = Bool(root, "hasMore") ?? ((actualOffset + tracks.Count) < total && tracks.Count > 0);
        return new TrackPage(tracks, total, actualOffset, actualLimit, hasMore);
    }

    public async Task<IReadOnlyList<RemoteTrack>> TracksFromAsync(string endpoint, CancellationToken ct)
    {
        using var doc = await GetJsonAsync(endpoint, ct);
        return ParseTracks(doc.RootElement, "tracks");
    }

    public async Task<ResolvedStream> ResolveDirectAsync(RemoteTrack track, CancellationToken ct)
    {
        using var doc = await GetJsonAsync($"/resolve/{Uri.EscapeDataString(track.Id)}", ct);
        var r = doc.RootElement;
        var url = Str(r, "streamUrl") ?? throw new ServiceException("El sidecar no devolvió streamUrl.");
        DateTimeOffset? exp = Str(r, "expiresAt") is { } es && DateTimeOffset.TryParse(es, out var dto) ? dto : null;
        return new ResolvedStream(
            url,
            "",
            exp,
            Str(r, "codec"),
            Double(r, "bitrateKbps"),
            track.Id,
            Int(r, "sampleRate"),
            Int(r, "bitDepth"),
            serviceId,
            IsFallback: false);
    }

    public async Task<RemoteLyrics?> LyricsAsync(string trackId, CancellationToken ct)
    {
        using var res = await transport.SendAsync(HttpMethod.Get, $"/lyrics/{Uri.EscapeDataString(trackId)}", null, ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new ServiceException(ExtractError(body, (int)res.StatusCode));
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        var synced = Str(r, "syncedLrc");
        var plain = Str(r, "plain");
        if (string.IsNullOrWhiteSpace(synced) && string.IsNullOrWhiteSpace(plain)) return null;
        return new RemoteLyrics(
            string.IsNullOrWhiteSpace(synced) ? null : synced,
            string.IsNullOrWhiteSpace(plain) ? null : plain,
            Str(r, "source") ?? serviceId);
    }

    private IReadOnlyList<RemoteTrack> ParseTracks(JsonElement root, string prop)
    {
        var list = new List<RemoteTrack>();
        if (!root.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            if (Str(e, "id") is not { } id || Str(e, "title") is not { } title) continue;
            list.Add(new RemoteTrack(
                serviceId,
                id,
                title,
                Str(e, "artist") ?? "",
                Str(e, "album"),
                Long(e, "durationMs") ?? 0,
                Str(e, "isrc"),
                Str(e, "coverUrl")));
        }
        return list;
    }

    private IReadOnlyList<RemoteAlbum> ParseAlbums(JsonElement root)
    {
        var list = new List<RemoteAlbum>();
        if (!root.TryGetProperty("albums", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            if (Str(e, "id") is not { } id || Str(e, "title") is not { } title) continue;
            list.Add(new RemoteAlbum(serviceId, id, title, Str(e, "artist") ?? "", Int(e, "year"), Int(e, "trackCount") ?? 0, Str(e, "coverUrl")));
        }
        return list;
    }

    private IReadOnlyList<RemoteArtist> ParseArtists(JsonElement root)
    {
        var list = new List<RemoteArtist>();
        if (!root.TryGetProperty("artists", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            if (Str(e, "id") is not { } id || Str(e, "name") is not { } name) continue;
            list.Add(new RemoteArtist(serviceId, id, name, Str(e, "coverUrl")));
        }
        return list;
    }

    private IReadOnlyList<RemotePlaylist> ParsePlaylists(JsonElement root)
    {
        var list = new List<RemotePlaylist>();
        if (!root.TryGetProperty("playlists", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var e in arr.EnumerateArray())
        {
            if (Str(e, "id") is not { } id || Str(e, "name") is not { } name) continue;
            list.Add(new RemotePlaylist(serviceId, id, name, Str(e, "owner"), Int(e, "trackCount") ?? 0, Str(e, "coverUrl")));
        }
        return list;
    }

    public static string ExtractError(string json, int status)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                return e.GetString()!;
        }
        catch (JsonException) { }
        return OAuth.ErrorText(json, status);
    }

    public static string? Str(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    public static int? Int(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var x) ? x : null;
    public static long? Long(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var x) ? x : null;
    public static double? Double(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
    public static bool? Bool(JsonElement e, string n) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(n, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;
}
