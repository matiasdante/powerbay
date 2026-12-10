using PowerBay.Interop;
using PowerBay.Library;
using PowerBay.Playback;

namespace PowerBay.Playback.Tests;

sealed class FakeEngine : IAudioEngine
{
    public int Serial, NextSerial, Counter;
    public string? Path, NextPath;
    public ReplayGainTags? LastRg, LastNextRg;
    public TimeSpan Pos;
    public PlayerState St = PlayerState.Idle;
    public HashSet<string> Broken = [];
    public int Open(string path, TimeSpan? s = null, TimeSpan? e = null, ReplayGainTags? rg = null)
    {
        if (Broken.Contains(path)) throw new PowerBayException("no abre " + path, -1);
        LastRg = rg; Path = path; Serial = ++Counter; NextSerial = 0; NextPath = null; Pos = TimeSpan.Zero; St = PlayerState.Paused; return Serial;
    }
    public int SetNext(string path, TimeSpan? s = null, TimeSpan? e = null, ReplayGainTags? rg = null)
    {
        if (Broken.Contains(path)) throw new PowerBayException("no abre " + path, -1);
        LastNextRg = rg; NextPath = path; return NextSerial = ++Counter;
    }
    public string? Headers;
    public void SetHttpHeaders(string? headers) => Headers = headers;
    public void ClearNext() { NextPath = null; NextSerial = 0; }
    public void Play() => St = PlayerState.Playing;
    public void Pause() => St = PlayerState.Paused;
    public void Seek(TimeSpan to) => Pos = to;
    public float Volume { set { } }
    public PlaybackPosition? Now => Serial == 0 ? null : new(Serial, Pos, TimeSpan.FromMinutes(3));
    public PlayerState State => St;
    // El core encadenó la siguiente sin hueco.
    public void Gapless() { Serial = NextSerial; Path = NextPath; NextSerial = 0; NextPath = null; Pos = TimeSpan.Zero; }
}

public class PlaybackTests
{
    static TrackRow T(int i) => new(i, $"t{i}.flac", $"Song {i}", "A", "B", null, null, null, i, 1, 180_000, "flac", 44100, 16, 2, null, 0, null, 0, 0, 1, 1, null, null, null, null);
    static List<TrackRow> Tracks(int n) => Enumerable.Range(1, n).Select(T).ToList();

    [Fact]
    public void Queue_order_repeat_and_shuffle()
    {
        var q = new PlayQueue(new Random(1));
        q.Set(Tracks(4), 1);
        Assert.Equal(2, q.Current!.Id);
        Assert.Equal(3, q.PeekNext()!.Id);
        q.MoveTo(3);
        Assert.Null(q.PeekNext());              // Off: fin de cola
        q.Repeat = RepeatMode.All;
        Assert.Equal(1, q.PeekNext()!.Id);      // All: vuelve al principio
        q.Repeat = RepeatMode.One;
        Assert.Equal(4, q.PeekNext()!.Id);
        Assert.True(q.AdvanceAuto()); Assert.Equal(4, q.Current!.Id);   // One: no se mueve solo

        q.Repeat = RepeatMode.Off;
        q.Shuffle = true;
        Assert.Equal(4, q.Current!.Id);         // la actual no cambia al activar shuffle
        Assert.Equal(0, q.Position);            // y queda primera
        Assert.Equal([1, 2, 3, 4], q.Items.Select(t => (int)t.Id).Order());   // misma pista, solo otro orden
        q.Shuffle = false;
        Assert.Equal(4, q.Current!.Id);
        Assert.Equal([1, 2, 3, 4], q.Items.Select(t => (int)t.Id));
    }

    [Fact]
    public void Queue_remove_keeps_current()
    {
        var q = new PlayQueue(); q.Set(Tracks(5), 2);   // actual = 3
        q.RemoveAt(0);                                  // quitar antes de la actual
        Assert.Equal(3, q.Current!.Id);
        q.PlayNext(T(9));
        Assert.Equal(9, q.PeekNext()!.Id);
        Assert.True(q.RemoveAt(q.Position));            // quitar la actual: pasa a la siguiente en esa posición
        Assert.Equal(9, q.Current!.Id);
    }

    [Fact]
    public void Gapless_advance_by_serial_and_preload()
    {
        var e = new FakeEngine(); var played = new List<long>(); var changed = new List<long?>();
        var c = new PlaybackController(e, played.Add); c.TrackChanged += t => changed.Add(t?.Id);
        c.Play(Tracks(3));
        Assert.Equal("t1.flac", e.Path); Assert.Equal("t2.flac", e.NextPath);   // precargó la siguiente

        e.Pos = TimeSpan.FromSeconds(40); c.Tick();
        Assert.Equal([1L], played);                                          // contó la reproducción pasados 30 s
        e.Gapless(); c.Tick();
        Assert.Equal(2, c.Current!.Id); Assert.Equal("t3.flac", e.NextPath); // avanzó y precargó la que sigue
        e.Gapless(); c.Tick();
        Assert.Equal(3, c.Current!.Id); Assert.Null(e.NextPath);             // última: sin siguiente
        Assert.Equal([1L, 2L, 3L], changed.Select(x => x!.Value));
        e.St = PlayerState.Ended; c.Tick();
        Assert.False(c.IsPlaying);
    }

    [Fact]
    public void Next_previous_and_failures()
    {
        var e = new FakeEngine(); var c = new PlaybackController(e);
        c.Play(Tracks(4));
        Assert.True(c.Next()); Assert.Equal("t2.flac", e.Path);
        e.Pos = TimeSpan.FromSeconds(10);
        Assert.True(c.Previous()); Assert.Equal(TimeSpan.Zero, e.Pos); Assert.Equal("t2.flac", e.Path);   // >3 s: reinicia
        Assert.True(c.Previous()); Assert.Equal("t1.flac", e.Path);

        e.Broken.Add("t3.flac");                       // pista ilegible: se salta
        c.JumpTo(1);
        e.Pos = TimeSpan.FromSeconds(1);
        Assert.True(c.Next());
        Assert.Equal("t4.flac", e.Path);
    }

    [Fact]
    public void Ended_without_gapless_falls_back_to_next()
    {
        var e = new FakeEngine(); var c = new PlaybackController(e);
        e.Broken.Add("t2.flac");                       // la precarga de t2 falla
        c.Play(Tracks(3));
        Assert.Null(e.NextPath);
        e.Broken.Clear(); e.St = PlayerState.Ended;
        c.Tick();
        Assert.Equal(2, c.Current!.Id); Assert.Equal("t2.flac", e.Path); Assert.True(c.IsPlaying);
    }

    [Fact]
    public void Repeat_one_loops_same_track()
    {
        var e = new FakeEngine(); var c = new PlaybackController(e);
        c.Queue.Repeat = RepeatMode.One;
        c.Play(Tracks(2));
        Assert.Equal("t1.flac", e.NextPath);
        e.Gapless(); c.Tick();
        Assert.Equal(1, c.Current!.Id);
    }

    [Fact]
    public void Edicion_de_cola()
    {
        var e = new FakeEngine(); var c = new PlaybackController(e);
        c.Play(Tracks(4), 1);                       // suena t2; siguiente t3
        Assert.Equal("t3.flac", e.NextPath);

        c.Enqueue(T(9));
        Assert.Equal([1, 2, 3, 4, 9], c.Queue.Items.Select(t => (int)t.Id));
        c.PlayNext(T(8));
        Assert.Equal([1, 2, 8, 3, 4, 9], c.Queue.Items.Select(t => (int)t.Id));
        Assert.Equal("t8.flac", e.NextPath);

        c.Move(5, 2);                               // t9 delante de t8; la actual (t2) no cambia
        Assert.Equal([1, 2, 9, 8, 3, 4], c.Queue.Items.Select(t => (int)t.Id));
        Assert.Equal(2, c.Queue.Current!.Id);
        Assert.Equal("t9.flac", e.NextPath);

        c.RemoveAt(2);                              // quita t9 (la siguiente): se vuelve a precargar
        Assert.Equal("t8.flac", e.NextPath);
        c.RemoveAt(c.Queue.Position);               // quita la actual: pasa a t8 sin dejar de sonar si sonaba
        Assert.Equal("t8.flac", e.Path); Assert.Equal(8, c.Queue.Current!.Id);

        c.ClearQueue();
        Assert.Equal([8], c.Queue.Items.Select(t => (int)t.Id));
        Assert.Null(e.NextPath);
        c.RemoveAt(0);
        Assert.Null(c.Queue.Current);
        c.Enqueue(T(5));                            // cola vacía: empieza a sonar
        Assert.Equal("t5.flac", e.Path); Assert.True(c.IsPlaying);
    }
}

public class ReplayGainPassTests
{
    [Fact]
    public void Track_tags_travel_with_open_and_next()
    {
        var e = new FakeEngine(); var c = new PlaybackController(e);
        var a = new TrackRow(1, "a.flac", "A", null, null, null, null, null, null, null, 180_000, "flac", 44100, 16, 2, null, 0, null, 0, 0, 1, 1, -7.5, 0.9, -9.0, 0.95);
        var b = a with { Id = 2, Path = "b.flac", RgTrackGainDb = null, RgAlbumGainDb = null };   // sin etiquetas
        c.Play([a, b]);
        Assert.Equal(new ReplayGainTags(-7.5f, 0.9f, -9.0f, 0.95f), e.LastRg);
        Assert.Null(e.LastNextRg);
    }
}

public class RestoreTests
{
    static TrackRow T(int i) => new(i, $"t{i}.flac", $"Song {i}", "A", "B", null, null, null, i, 1, 180_000, "flac", 44100, 16, 2, null, 0, null, 0, 0, 1, 1, null, null, null, null);

    [Fact]
    public void Restore_opens_paused_at_position_without_reshuffling()
    {
        var e = new FakeEngine(); var c = new PlaybackController(e);
        var order = new[] { 4, 2, 5, 1, 3 }.Select(T).ToList();
        c.Restore(order, 2, true, RepeatMode.All, TimeSpan.FromSeconds(42));
        Assert.Equal(5, c.Current!.Id);
        Assert.Equal("t5.flac", e.Path);
        Assert.Equal(TimeSpan.FromSeconds(42), e.Pos);
        Assert.False(c.IsPlaying); Assert.Equal(PlayerState.Paused, e.St);
        Assert.Equal([4, 2, 5, 1, 3], c.Queue.Items.Select(x => (int)x.Id));   // orden intacto
        Assert.True(c.Queue.Shuffle); Assert.Equal(RepeatMode.All, c.Queue.Repeat);
        Assert.Equal("t1.flac", e.NextPath);                                    // precarga la siguiente en el orden guardado
    }
}

sealed class FakeStreams : IStreamSource
{
    public Dictionary<string, TaskCompletionSource> Gates = [];
    public HashSet<string> Ready = [];
    public int Ensures;
    public bool IsRemote(string path) => path.StartsWith("pbstream://");
    public bool TryGetReady(string path, out string url, out string? headers)
    {
        url = "https://cdn/" + path[11..]; headers = "User-Agent: x";
        return Ready.Contains(path);
    }
    public string? ThrowSync;   // simula una fuente que falla antes de devolver la tarea
    public Task EnsureAsync(string path)
    {
        Ensures++;
        if (ThrowSync is { } m) throw new InvalidOperationException(m);
        var g = Gates[path] = new TaskCompletionSource();
        return g.Task.ContinueWith(t => { if (t.IsCompletedSuccessfully) Ready.Add(path); return t; }).Unwrap();
    }
    public void Finish(string path) => Gates[path].SetResult();
    public void Fail(string path, string why) => Gates[path].SetException(new Exception(why));
}

public class RemoteTrackTests
{
    static TrackRow R(string id) => new(0, "pbstream://yt/" + id, id, "A", null, null, null, null, null, null, 180_000, "stream", 0, null, 2, null, 0, null, 0, 0, 0, 0, null, null, null, null);
    static TrackRow L(int i) => new(i, $"t{i}.flac", $"Song {i}", "A", "B", null, null, null, i, 1, 180_000, "flac", 44100, 16, 2, null, 0, null, 0, 0, 1, 1, null, null, null, null);

    [Fact]
    public async Task Remote_track_opens_after_resolving_without_blocking_and_sets_headers()
    {
        var e = new FakeEngine(); var s = new FakeStreams(); var pc = new PlaybackController(e, null, s);
        TrackRow? shown = null; pc.TrackChanged += t => shown = t;
        TrackRow? ready = null; pc.TrackReady += t => ready = t;
        pc.Play([R("a")]);
        Assert.Equal("a", shown!.Title); Assert.Null(e.Path); Assert.Null(ready); // mostrada, aún sin abrir
        pc.Tick(); Assert.Null(e.Path); Assert.Null(ready);
        s.Finish("pbstream://yt/a");
        await Task.Delay(20); pc.Tick();
        Assert.Equal("https://cdn/yt/a", e.Path); Assert.Equal("User-Agent: x", e.Headers);
        Assert.Equal(PlayerState.Playing, e.St);
        Assert.Equal("a", ready!.Title);
    }

    [Fact]
    public async Task Pending_pauses_previous_audio_and_stays_paused_if_user_paused()
    {
        var e = new FakeEngine(); var s = new FakeStreams(); var pc = new PlaybackController(e, null, s);
        pc.Play([L(1), R("a")]);
        Assert.Equal(PlayerState.Playing, e.St);
        pc.Next();
        Assert.Equal(PlayerState.Paused, e.St);                          // no sigue sonando la anterior
        pc.Toggle();                                                     // el usuario pausa mientras resuelve
        Assert.Equal(PlayerState.Paused, e.St);
        s.Finish("pbstream://yt/a"); await Task.Delay(20); pc.Tick();
        Assert.Equal("https://cdn/yt/a", e.Path); Assert.Equal(PlayerState.Paused, e.St);
    }

    [Fact]
    public async Task Failed_resolve_reports_and_skips_to_next()
    {
        var e = new FakeEngine(); var s = new FakeStreams(); var pc = new PlaybackController(e, null, s);
        var errs = new List<string>(); pc.TrackFailed += (_, m) => errs.Add(m);
        pc.Play([R("bad"), L(2)]);
        s.Fail("pbstream://yt/bad", "sin audio"); await Task.Delay(20); pc.Tick();
        Assert.Equal(["sin audio"], errs);
        Assert.Equal("t2.flac", e.Path); Assert.Equal(PlayerState.Playing, e.St);
    }

    [Fact]
    public void Synchronous_source_failure_is_reported_instead_of_crashing()
    {
        var e = new FakeEngine(); var s = new FakeStreams { ThrowSync = "falta yt-dlp" }; var pc = new PlaybackController(e, null, s);
        var errs = new List<string>(); pc.TrackFailed += (_, m) => errs.Add(m);
        pc.Play([R("a"), L(2)]);
        pc.Tick();
        Assert.Equal(["falta yt-dlp"], errs);
        Assert.Equal("t2.flac", e.Path);
    }

    [Fact]
    public async Task Next_remote_is_prefetched_and_preloaded_gapless()
    {
        var e = new FakeEngine(); var s = new FakeStreams(); var pc = new PlaybackController(e, null, s);
        pc.Play([L(1), R("a")]);
        Assert.Null(e.NextPath); Assert.Equal(1, s.Ensures);             // resolviendo la siguiente mientras suena la actual
        s.Finish("pbstream://yt/a"); await Task.Delay(20); pc.Tick();
        Assert.Equal("https://cdn/yt/a", e.NextPath);
    }

    [Fact]
    public async Task Remote_tracks_are_not_recorded_as_plays()
    {
        var e = new FakeEngine(); var s = new FakeStreams(); var ids = new List<long>();
        var pc = new PlaybackController(e, ids.Add, s);
        pc.Play([R("a")]); s.Finish("pbstream://yt/a"); await Task.Delay(20); pc.Tick();
        e.Pos = TimeSpan.FromSeconds(90); pc.Tick();
        Assert.Empty(ids);
    }

    [Fact]
    public async Task Restore_remote_applies_saved_position_once_resolved()
    {
        var e = new FakeEngine(); var s = new FakeStreams(); var pc = new PlaybackController(e, null, s);
        pc.Restore([R("a")], 0, false, RepeatMode.Off, TimeSpan.FromSeconds(42));
        s.Finish("pbstream://yt/a"); await Task.Delay(20); pc.Tick();
        Assert.Equal(TimeSpan.FromSeconds(42), e.Pos); Assert.Equal(PlayerState.Paused, e.St);
    }
}
