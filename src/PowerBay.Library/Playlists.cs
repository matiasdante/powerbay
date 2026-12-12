using Microsoft.Data.Sqlite;

namespace PowerBay.Library;

public sealed record PlaylistRow(long Id, string Name, int Count, string Kind = "local");
public sealed record PlaylistRemoteItem(string Service, string RemoteId, string Title, string Artist, string? Album, long DurationMs, string? Isrc, string? CoverUrl);
public sealed record PlaylistEntry(TrackRow? LocalTrack, PlaylistRemoteItem? RemoteTrack);
public sealed record PlaylistEntryInput(long? LocalTrackId, PlaylistRemoteItem? Remote);
public sealed record BookmarkRow(long Id, long TrackId, long PositionMs, long CreatedAt);

/// <summary>Listas de reproducción locales y universales (mezclan pistas locales y de servicios) y marcadores de posición por pista.</summary>
public sealed class PlaylistStore(LibraryDb db, LibraryRepo repo)
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    public IReadOnlyList<PlaylistRow> List()
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, """
            SELECT p.id, p.name,
                   (SELECT COUNT(*) FROM playlist_items i WHERE i.playlist_id = p.id) +
                   (SELECT COUNT(*) FROM playlist_remote_items r WHERE r.playlist_id = p.id),
                   p.kind
            FROM playlists p
            ORDER BY p.name COLLATE NOCASE
            """);
        using var r = cmd.ExecuteReader();
        var l = new List<PlaylistRow>();
        while (r.Read()) l.Add(new(r.GetInt64(0), r.GetString(1), r.GetInt32(2), r.GetString(3)));
        return l;
    }

    public PlaylistRow? Get(long id) => List().FirstOrDefault(p => p.Id == id);

    /// <summary>Crea la lista; si el nombre ya existe devuelve la existente.</summary>
    public long Create(string name, string kind = "local")
    {
        name = name.Trim();
        if (name.Length == 0) throw new ArgumentException("nombre vacío", nameof(name));
        var normKind = kind.ToLowerInvariant() switch
        {
            "universal" => "universal",
            "yt" => "yt",
            _ => "local",
        };
        using var c = db.Connect();
        using (var q = LibraryDb.Cmd(c, "SELECT id FROM playlists WHERE name=@n COLLATE NOCASE", ("@n", name)))
            if (q.ExecuteScalar() is { } existing) return Convert.ToInt64(existing);
        using var cmd = LibraryDb.Cmd(c, "INSERT INTO playlists(name, kind, created_at, updated_at) VALUES (@n, @k, @t, @t); SELECT last_insert_rowid()", ("@n", name), ("@k", normKind), ("@t", Now));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void Rename(long id, string name) => Run("UPDATE playlists SET name=@n, updated_at=@t WHERE id=@i", ("@n", name.Trim()), ("@t", Now), ("@i", id));
    public void Delete(long id) => Run("DELETE FROM playlists WHERE id=@i", ("@i", id));

    public IReadOnlyList<TrackRow> Tracks(long id)
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, "SELECT track_id FROM playlist_items WHERE playlist_id=@i ORDER BY position", ("@i", id));
        using var r = cmd.ExecuteReader();
        var ids = new List<long>();
        while (r.Read()) ids.Add(r.GetInt64(0));
        var byId = repo.TracksByIds(ids.Distinct()).ToDictionary(t => t.Id);
        return ids.Where(byId.ContainsKey).Select(i => byId[i]).ToList();   // respeta orden y repeticiones
    }

    /// <summary>Devuelve todas las entradas (locales y remotas) de la lista en su orden exacto.</summary>
    public IReadOnlyList<PlaylistEntry> Entries(long id)
    {
        using var c = db.Connect();
        var localPos = new List<(long Pos, long TrackId)>();
        using (var cmd = LibraryDb.Cmd(c, "SELECT position, track_id FROM playlist_items WHERE playlist_id=@i ORDER BY position", ("@i", id)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) localPos.Add((r.GetInt64(0), r.GetInt64(1)));

        var remotePos = new List<(long Pos, PlaylistRemoteItem Item)>();
        using (var cmd = LibraryDb.Cmd(c, "SELECT position, service, remote_id, title, artist, album, duration_ms, isrc, cover_url FROM playlist_remote_items WHERE playlist_id=@i ORDER BY position", ("@i", id)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                remotePos.Add((r.GetInt64(0), new PlaylistRemoteItem(
                    r.GetString(1),
                    r.GetString(2),
                    r.GetString(3),
                    r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.GetInt64(6),
                    r.IsDBNull(7) ? null : r.GetString(7),
                    r.IsDBNull(8) ? null : r.GetString(8))));

        var byId = localPos.Count > 0
            ? repo.TracksByIds(localPos.Select(x => x.TrackId).Distinct()).ToDictionary(t => t.Id)
            : new Dictionary<long, TrackRow>();

        var combined = new List<(long Pos, PlaylistEntry Entry)>(localPos.Count + remotePos.Count);
        foreach (var (p, tid) in localPos)
            if (byId.TryGetValue(tid, out var tr)) combined.Add((p, new PlaylistEntry(tr, null)));
        foreach (var (p, rem) in remotePos)
            combined.Add((p, new PlaylistEntry(null, rem)));
        return combined.OrderBy(x => x.Pos).Select(x => x.Entry).ToList();
    }

    public void Add(long id, IEnumerable<long> trackIds) =>
        AddEntries(id, trackIds.Select(tid => new PlaylistEntryInput(tid, null)));

    public void AddRemote(long id, IEnumerable<PlaylistRemoteItem> items) =>
        AddEntries(id, items.Select(rem => new PlaylistEntryInput(null, rem)));

    public void AddEntries(long id, IEnumerable<PlaylistEntryInput> entries)
    {
        var list = entries.ToList();
        if (list.Count == 0) return;
        using var c = db.Connect();
        using var tx = c.BeginTransaction();
        long pos;
        using (var m = LibraryDb.Cmd(c, """
            SELECT MAX(p) FROM (
              SELECT COALESCE(MAX(position)+1, 0) AS p FROM playlist_items WHERE playlist_id=@i
              UNION ALL
              SELECT COALESCE(MAX(position)+1, 0) AS p FROM playlist_remote_items WHERE playlist_id=@i
            )
            """, ("@i", id)))
        {
            m.Transaction = tx;
            pos = Convert.ToInt64(m.ExecuteScalar());
        }
        foreach (var e in list)
        {
            if (e.LocalTrackId is { } tid)
            {
                using var ins = LibraryDb.Cmd(c, "INSERT INTO playlist_items(playlist_id, position, track_id) VALUES (@p, @o, @t)", ("@p", id), ("@o", pos++), ("@t", tid));
                ins.Transaction = tx; ins.ExecuteNonQuery();
            }
            else if (e.Remote is { } rem)
            {
                using var ins = LibraryDb.Cmd(c, """
                    INSERT INTO playlist_remote_items(playlist_id, position, service, remote_id, title, artist, album, duration_ms, isrc, cover_url)
                    VALUES (@p, @o, @s, @r, @ti, @ar, @al, @d, @is, @cv)
                    """,
                    ("@p", id), ("@o", pos++), ("@s", rem.Service), ("@r", rem.RemoteId),
                    ("@ti", rem.Title), ("@ar", rem.Artist), ("@al", rem.Album),
                    ("@d", rem.DurationMs), ("@is", rem.Isrc), ("@cv", rem.CoverUrl));
                ins.Transaction = tx; ins.ExecuteNonQuery();
            }
        }
        using (var u = LibraryDb.Cmd(c, "UPDATE playlists SET updated_at=@t WHERE id=@i", ("@t", Now), ("@i", id))) { u.Transaction = tx; u.ExecuteNonQuery(); }
        tx.Commit();
    }

    /// <summary>Quita el ítem en <paramref name="position"/> (índice 0..n-1 en el orden actual) y reindexa.</summary>
    public void RemoveAt(long id, int position) => Rewrite(id, l => { if (position >= 0 && position < l.Count) l.RemoveAt(position); });

    public void Move(long id, int from, int to) => Rewrite(id, l =>
    {
        if (from < 0 || from >= l.Count || to < 0 || to >= l.Count) return;
        var t = l[from]; l.RemoveAt(from); l.Insert(to, t);
    });

    private void Rewrite(long id, Action<List<(long? TrackId, PlaylistRemoteItem? Remote)>> edit)
    {
        using var c = db.Connect();
        using var tx = c.BeginTransaction();
        var merged = new List<(long Pos, long? TrackId, PlaylistRemoteItem? Remote)>();
        using (var q = LibraryDb.Cmd(c, "SELECT position, track_id FROM playlist_items WHERE playlist_id=@i ORDER BY position", ("@i", id)))
        {
            q.Transaction = tx;
            using var r = q.ExecuteReader();
            while (r.Read()) merged.Add((r.GetInt64(0), r.GetInt64(1), null));
        }
        using (var q = LibraryDb.Cmd(c, "SELECT position, service, remote_id, title, artist, album, duration_ms, isrc, cover_url FROM playlist_remote_items WHERE playlist_id=@i ORDER BY position", ("@i", id)))
        {
            q.Transaction = tx;
            using var r = q.ExecuteReader();
            while (r.Read())
                merged.Add((r.GetInt64(0), null, new PlaylistRemoteItem(
                    r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetString(5), r.GetInt64(6),
                    r.IsDBNull(7) ? null : r.GetString(7), r.IsDBNull(8) ? null : r.GetString(8))));
        }
        var list = merged.OrderBy(x => x.Pos).Select(x => (x.TrackId, x.Remote)).ToList();
        edit(list);
        using (var d = LibraryDb.Cmd(c, "DELETE FROM playlist_items WHERE playlist_id=@i", ("@i", id))) { d.Transaction = tx; d.ExecuteNonQuery(); }
        using (var d = LibraryDb.Cmd(c, "DELETE FROM playlist_remote_items WHERE playlist_id=@i", ("@i", id))) { d.Transaction = tx; d.ExecuteNonQuery(); }
        for (var p = 0; p < list.Count; p++)
        {
            var (tid, rem) = list[p];
            if (tid is { } localId)
            {
                using var ins = LibraryDb.Cmd(c, "INSERT INTO playlist_items(playlist_id, position, track_id) VALUES (@i, @p, @t)", ("@i", id), ("@p", p), ("@t", localId));
                ins.Transaction = tx; ins.ExecuteNonQuery();
            }
            else if (rem is not null)
            {
                using var ins = LibraryDb.Cmd(c, """
                    INSERT INTO playlist_remote_items(playlist_id, position, service, remote_id, title, artist, album, duration_ms, isrc, cover_url)
                    VALUES (@i, @p, @s, @r, @ti, @ar, @al, @d, @is, @cv)
                    """,
                    ("@i", id), ("@p", p), ("@s", rem.Service), ("@r", rem.RemoteId),
                    ("@ti", rem.Title), ("@ar", rem.Artist), ("@al", rem.Album),
                    ("@d", rem.DurationMs), ("@is", rem.Isrc), ("@cv", rem.CoverUrl));
                ins.Transaction = tx; ins.ExecuteNonQuery();
            }
        }
        tx.Commit();
    }

    // ---- marcadores ----
    public void AddBookmark(long trackId, long positionMs) =>
        Run("INSERT OR IGNORE INTO bookmarks(track_id, position_ms, created_at) VALUES (@t, @p, @c)", ("@t", trackId), ("@p", Math.Max(0, positionMs)), ("@c", Now));

    public IReadOnlyList<BookmarkRow> Bookmarks(long trackId)
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, "SELECT id, track_id, position_ms, created_at FROM bookmarks WHERE track_id=@t ORDER BY position_ms", ("@t", trackId));
        using var r = cmd.ExecuteReader();
        var l = new List<BookmarkRow>();
        while (r.Read()) l.Add(new(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)));
        return l;
    }

    public void DeleteBookmark(long id) => Run("DELETE FROM bookmarks WHERE id=@i", ("@i", id));

    private void Run(string sql, params (string, object?)[] ps)
    {
        using var c = db.Connect();
        using var cmd = LibraryDb.Cmd(c, sql, ps);
        cmd.ExecuteNonQuery();
    }
}
