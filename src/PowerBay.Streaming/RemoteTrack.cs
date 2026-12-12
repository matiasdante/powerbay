namespace PowerBay.Streaming;

/// <summary>Pista de un servicio de streaming (Spotify, TIDAL o YouTube).</summary>
public sealed record RemoteTrack(string Service, string Id, string Title, string Artist, string? Album, long DurationMs, string? Isrc, string? CoverUrl)
{
    /// <summary>Solo el primer artista ("Queen, David Bowie" -> "Queen"): casa mejor con el canal y la búsqueda de YouTube.</summary>
    public string PrimaryArtist => Artist.Split(',', 2)[0].Trim();

    /// <summary>Clave estable para cachés y para la ruta virtual de la cola.</summary>
    public string Key => $"{Service}:{Id}";

    /// <summary>Ruta virtual que se guarda en la cola: <c>pbstream://spotify/ID</c>.</summary>
    public string Uri => $"pbstream://{Service}/{Id}";

    public static bool IsStreamUri(string path) => path.StartsWith("pbstream://", StringComparison.Ordinal);

    public static (string Service, string Id)? ParseUri(string path)
    {
        if (!IsStreamUri(path)) return null;
        var rest = path["pbstream://".Length..];
        var i = rest.IndexOf('/');
        return i > 0 && i < rest.Length - 1 ? (rest[..i], rest[(i + 1)..]) : null;
    }
}

public sealed record RemoteAlbum(string Service, string Id, string Title, string Artist, int? Year, int TrackCount, string? CoverUrl);
public sealed record RemoteArtist(string Service, string Id, string Name, string? CoverUrl);
public sealed record RemotePlaylist(string Service, string Id, string Name, string? Owner, int TrackCount, string? CoverUrl);

/// <summary>Una lista de un servicio (playlist o "me gusta"). <see cref="Id"/> = "liked" para las canciones guardadas.</summary>
public sealed record RemoteList(string Id, string Name, int Count, string? CoverUrl = null);

public sealed record TrackPage(IReadOnlyList<RemoteTrack> Tracks, int Total, int Offset, int Limit, bool HasMore);

public enum SearchFilter { Tracks, Albums, Artists, Playlists }

public sealed record SearchResults(
    IReadOnlyList<RemoteTrack> Tracks,
    IReadOnlyList<RemoteAlbum> Albums,
    IReadOnlyList<RemoteArtist> Artists,
    IReadOnlyList<RemotePlaylist> Playlists)
{
    public static readonly SearchResults Empty = new([], [], [], []);
}

public sealed record RemoteLyrics(string? SyncedLrc, string? Plain, string? Source);

/// <summary>Contrato de servicio de streaming (catálogo, búsqueda tipada, listas y letras).</summary>
public interface IMusicService
{
    string Name { get; }
    string Id { get; }
    bool SignedIn { get; }
    Task<SearchResults> SearchAsync(string query, SearchFilter filter = SearchFilter.Tracks, CancellationToken ct = default);
    Task<IReadOnlyList<RemoteList>> ListsAsync(CancellationToken ct = default);
    Task<IReadOnlyList<RemoteAlbum>> SavedAlbumsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteAlbum>>([]);
    Task<IReadOnlyList<RemoteArtist>> SavedArtistsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteArtist>>([]);
    Task<IReadOnlyList<RemoteTrack>> ListTracksAsync(string listId, CancellationToken ct = default);
    Task<TrackPage> ListTracksPageAsync(string listId, int offset = 0, int limit = 50, CancellationToken ct = default) =>
        SliceDefaultPageAsync(ListTracksAsync(listId, ct), offset, limit);
    Task<IReadOnlyList<RemoteTrack>> AlbumTracksAsync(string albumId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteTrack>>([]);
    Task<TrackPage> AlbumTracksPageAsync(string albumId, int offset = 0, int limit = 50, CancellationToken ct = default) =>
        SliceDefaultPageAsync(AlbumTracksAsync(albumId, ct), offset, limit);
    Task<IReadOnlyList<RemoteTrack>> ArtistTracksAsync(string artistId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteTrack>>([]);
    Task<RemoteLyrics?> LyricsAsync(string trackId, CancellationToken ct = default) => Task.FromResult<RemoteLyrics?>(null);
    Task<RemoteList> CreatePlaylistAsync(string name, CancellationToken ct = default) =>
        throw new NotSupportedException($"Crear listas no está soportado en {Name}.");
    Task AddTracksToPlaylistAsync(string playlistId, IReadOnlyList<string> trackIds, CancellationToken ct = default) =>
        throw new NotSupportedException($"Agregar pistas a listas no está soportado en {Name}.");

    private static async Task<TrackPage> SliceDefaultPageAsync(Task<IReadOnlyList<RemoteTrack>> allTask, int offset, int limit)
    {
        var all = await allTask;
        var lim = Math.Clamp(limit, 1, 50);
        var page = all.Skip(offset).Take(lim).ToList();
        return new TrackPage(page, all.Count, offset, lim, offset + page.Count < all.Count);
    }
}

/// <summary>Un resultado de búsqueda de audio (p. ej. un video de YouTube).</summary>
public sealed record Candidate(string Id, string Title, string Channel, long DurationMs, string Url);

/// <summary>Stream directo listo para abrir con FFmpeg. <see cref="Headers"/>: una línea "Nombre: valor" por cabecera.</summary>
public sealed record ResolvedStream(
    string Url,
    string Headers,
    DateTimeOffset? ExpiresAt,
    string? Codec,
    double? BitrateKbps,
    string SourceId,
    int? SampleRate = null,
    int? BitDepth = null,
    string? Provider = null,
    bool IsFallback = false)
{
    public bool Fresh => ExpiresAt is null || ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(5);
}
