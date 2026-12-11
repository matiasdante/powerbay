using Microsoft.Data.Sqlite;

namespace PowerBay.Library;

/// <summary>Consultas de solo lectura (más contadores de reproducción y rating) sobre la biblioteca.</summary>
public sealed class LibraryRepo(LibraryDb db)
{
    private const string TrackSelect = """
        SELECT t.id, t.path, t.title, ar.name, al.title, aa.name, g.name, t.year, t.track_no, t.disc_no, t.duration_ms, t.codec,
               t.sample_rate, t.bit_depth, t.channels, t.bitrate_kbps, t.cue_start_ms, t.cue_end_ms, t.rating, t.play_count,
               t.folder_id, t.album_id, t.rg_track_gain_db, t.rg_track_peak, t.rg_album_gain_db, t.rg_album_peak
        FROM tracks t
        LEFT JOIN artists ar ON ar.id = t.artist_id
        LEFT JOIN albums  al ON al.id = t.album_id
        LEFT JOIN artists aa ON aa.id = al.album_artist_id
        LEFT JOIN genres  g  ON g.id  = t.genre_id
        """;

    public IReadOnlyList<TrackRow> Tracks(TrackFilter? f = null)
    {
        f ??= new TrackFilter();
        var where = new List<string>();
        var ps = new List<(string, object?)>();
        void W(string cond, string n, object v) { where.Add(cond); ps.Add((n, v)); }
        if (f.AlbumId is { } a) W("t.album_id=@a", "@a", a);
        if (f.ArtistId is { } ar) W("t.artist_id=@ar", "@ar", ar);
        if (f.GenreId is { } g) W("t.genre_id=@g", "@g", g);
        if (f.ComposerId is { } co) W("t.composer_id=@co", "@co", co);
        if (f.FolderId is { } fo) W("t.folder_id=@fo", "@fo", fo);
        if (f.Year is { } y) W("t.year=@y", "@y", y);
        if (f.OnlyPlayed) where.Add("t.play_count>0");
        if (f.OnlyRated) where.Add("t.rating>0");

        var sort = f.Sort switch
        {
            TrackSort.Title => "t.title COLLATE NOCASE",
            TrackSort.Artist => "ar.name COLLATE NOCASE, al.title COLLATE NOCASE, t.disc_no, t.track_no",
            TrackSort.Album => "al.title COLLATE NOCASE, t.disc_no, t.track_no, t.title COLLATE NOCASE",
            TrackSort.Added => "t.added_at DESC",
            TrackSort.MostPlayed => "t.play_count DESC, t.last_played_at DESC",
            TrackSort.TopRated => "t.rating DESC, t.play_count DESC",
            TrackSort.Year => "t.year, al.title COLLATE NOCASE, t.disc_no, t.track_no",
            _ => f.AlbumId is not null ? "t.disc_no, t.track_no, t.title COLLATE NOCASE" : "t.title COLLATE NOCASE",
        };
        var sql = TrackSelect + (where.Count > 0 ? " WHERE " + string.Join(" AND ", where) : "")
                  + " ORDER BY " + sort + ", t.cue_start_ms" + (f.Limit > 0 ? $" LIMIT {f.Limit}" : "");
        return ReadTracks(sql, ps.ToArray());
    }

    public TrackRow? Track(long id) => ReadTracks(TrackSelect + " WHERE t.id=@i", ("@i", id)).FirstOrDefault();

    public IReadOnlyList<TrackRow> TracksByIds(IEnumerable<long> ids)
    {
        var list = ids.ToList();
        if (list.Count == 0) return [];
        var map = ReadTracks(TrackSelect + $" WHERE t.id IN ({string.Join(',', list.Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)))})")
            .ToDictionary(t => t.Id);
        return list.Where(map.ContainsKey).Select(i => map[i]).ToList();   // conserva el orden pedido
    }

    public IReadOnlyList<TrackRow> Search(string text, int limit = 200)
    {
        var q = ToFtsQuery(text);
        if (q is null) return [];
        return ReadTracks(TrackSelect + " WHERE t.id IN (SELECT rowid FROM tracks_fts WHERE tracks_fts MATCH @q) ORDER BY t.title COLLATE NOCASE LIMIT " + limit, ("@q", q));
    }

    /// <summary>Cada palabra se cita y se busca por prefijo; evita errores de sintaxis FTS5 con la entrada del usuario.</summary>
    internal static string? ToFtsQuery(string text)
    {
        var words = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w.Replace("\"", "")).Where(w => w.Length > 0).ToList();
        return words.Count == 0 ? null : string.Join(' ', words.Select(w => $"\"{w}\"*"));
    }

    public IReadOnlyList<GroupRow> Albums() => Groups("""
        SELECT al.id, al.title, COUNT(t.id), ar.name FROM albums al JOIN tracks t ON t.album_id=al.id
        LEFT JOIN artists ar ON ar.id=al.album_artist_id GROUP BY al.id ORDER BY al.title COLLATE NOCASE
        """);
    public IReadOnlyList<GroupRow> Artists() => Groups("""
        SELECT a.id, a.name, COUNT(t.id), NULL FROM artists a JOIN tracks t ON t.artist_id=a.id GROUP BY a.id ORDER BY a.sort_name COLLATE NOCASE
        """);
    public IReadOnlyList<GroupRow> AlbumArtists() => Groups("""
        SELECT a.id, a.name, COUNT(t.id), NULL FROM artists a JOIN albums al ON al.album_artist_id=a.id JOIN tracks t ON t.album_id=al.id
        GROUP BY a.id ORDER BY a.sort_name COLLATE NOCASE
        """);
    public IReadOnlyList<GroupRow> Genres() => Groups("SELECT g.id, g.name, COUNT(t.id), NULL FROM genres g JOIN tracks t ON t.genre_id=g.id GROUP BY g.id ORDER BY g.name COLLATE NOCASE");
    public IReadOnlyList<GroupRow> Composers() => Groups("SELECT c.id, c.name, COUNT(t.id), NULL FROM composers c JOIN tracks t ON t.composer_id=c.id GROUP BY c.id ORDER BY c.name COLLATE NOCASE");
    public IReadOnlyList<GroupRow> Years() => Groups("SELECT year, CAST(year AS TEXT), COUNT(*), NULL FROM tracks WHERE year IS NOT NULL GROUP BY year ORDER BY year DESC");

    /// <summary>Hijos de una carpeta (null = raíces) con el total de pistas bajo cada una.</summary>
    public IReadOnlyList<GroupRow> FolderChildren(long? parentId) => Groups("""
        SELECT f.id, f.name, (SELECT COUNT(*) FROM tracks t JOIN folders ff ON ff.id=t.folder_id
                              WHERE ff.path = f.path OR substr(ff.path,1,length(f.path)+1) = f.path || '\'), f.path
        FROM folders f WHERE f.parent_id IS @p ORDER BY f.name COLLATE NOCASE
        """, ("@p", parentId));

    /// <summary>Todas las carpetas que contienen pistas (lista plana).</summary>
    public IReadOnlyList<GroupRow> FoldersFlat() => Groups("""
        SELECT f.id, f.name, COUNT(t.id), f.path FROM folders f JOIN tracks t ON t.folder_id=f.id GROUP BY f.id ORDER BY f.path COLLATE NOCASE
        """);

    public GroupRow? Folder(long id) => Groups("""
        SELECT f.id, f.name, (SELECT COUNT(*) FROM tracks t WHERE t.folder_id=f.id), f.path FROM folders f WHERE f.id=@i
        """, ("@i", id)).FirstOrDefault();

    public int TrackCount() => Convert.ToInt32(Scalar("SELECT COUNT(*) FROM tracks"));

    public void RecordPlay(long trackId) =>
        Run("UPDATE tracks SET play_count=play_count+1, last_played_at=@t WHERE id=@i", ("@t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), ("@i", trackId));
    public void SetRating(long trackId, int rating) =>
        Run("UPDATE tracks SET rating=@r WHERE id=@i", ("@r", Math.Clamp(rating, 0, 5)), ("@i", trackId));

    // ---- roots ----
    public IReadOnlyList<string> Roots()
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, "SELECT path FROM library_roots WHERE enabled=1 ORDER BY path");
        using var r = cmd.ExecuteReader();
        var l = new List<string>();
        while (r.Read()) l.Add(r.GetString(0));
        return l;
    }

    // ---- infra ----
    private IReadOnlyList<GroupRow> Groups(string sql, params (string, object?)[] ps)
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, sql, ps);
        using var r = cmd.ExecuteReader();
        var l = new List<GroupRow>();
        while (r.Read()) l.Add(new GroupRow(r.GetInt64(0), r.IsDBNull(1) ? "" : r.GetString(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetString(3)));
        return l;
    }

    private List<TrackRow> ReadTracks(string sql, params (string, object?)[] ps)
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, sql, ps);
        using var r = cmd.ExecuteReader();
        var l = new List<TrackRow>();
        while (r.Read())
        {
            string? S(int i) => r.IsDBNull(i) ? null : r.GetString(i);
            int? I(int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
            long? L(int i) => r.IsDBNull(i) ? null : r.GetInt64(i);
            double? D(int i) => r.IsDBNull(i) ? null : r.GetDouble(i);
            l.Add(new TrackRow(r.GetInt64(0), r.GetString(1), r.GetString(2), S(3), S(4), S(5), S(6), I(7), I(8), I(9),
                r.GetInt64(10), r.GetString(11), r.GetInt32(12), I(13), r.GetInt32(14), I(15), r.GetInt64(16), L(17),
                r.GetInt32(18), r.GetInt32(19), r.GetInt64(20), L(21), D(22), D(23), D(24), D(25)));
        }
        return l;
    }

    private object? Scalar(string sql, params (string, object?)[] ps)
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, sql, ps);
        return cmd.ExecuteScalar();
    }

    private void Run(string sql, params (string, object?)[] ps)
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, sql, ps);
        cmd.ExecuteNonQuery();
    }
}
