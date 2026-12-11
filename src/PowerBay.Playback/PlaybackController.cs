using PowerBay.Interop;
using PowerBay.Library;

namespace PowerBay.Playback;

/// <summary>Pistas que no están en disco (Spotify/Tidal/YouTube vía yt-dlp): la ruta es un identificador y la URL real se resuelve aparte.</summary>
public interface IStreamSource
{
    bool IsRemote(string path);
    /// <summary>Sin esperar: la URL ya resuelta, si la hay.</summary>
    bool TryGetReady(string path, out string url, out string? headers);
    /// <summary>Resuelve en segundo plano; falla con el motivo legible para el usuario.</summary>
    Task EnsureAsync(string path);
}

/// <summary>
/// Decide qué suena y cuándo: abre la pista actual, precarga la siguiente (gapless) y, al sondear (<see cref="Tick"/>,
/// ~10 veces/s desde el hilo de UI), detecta que el core cambió de pista por el serial. Todo desde un solo hilo.
/// </summary>
public sealed class PlaybackController(IAudioEngine engine, Action<long>? recordPlay = null, IStreamSource? streams = null)
{
    private int _curSerial, _nextSerial;
    private bool _counted, _endHandled;
    // Pista remota todavía sin URL: el audio anterior queda en pausa y Tick abre la nueva al resolverse (sin bloquear la UI).
    private (TrackRow Track, Task Task, TimeSpan? Seek)? _pending;
    private (TrackRow Track, Task Task)? _prefetch;

    public PlayQueue Queue { get; } = new();
    public bool IsPlaying { get; private set; }

    public event Action<TrackRow?>? TrackChanged;
    public event Action<TrackRow>? TrackReady;
    public event Action? StateChanged;
    public event Action<TrackRow, string>? TrackFailed;

    public TrackRow? Current => Queue.Current;
    public PlaybackPosition? Now => engine.Now;

    public void Play(IReadOnlyList<TrackRow> tracks, int start = 0, bool shuffle = false)
    {
        Queue.Shuffle = shuffle;
        Queue.Set(tracks, start);
        if (!OpenCurrent()) return;
        SetPlaying(true);
    }

    /// <summary>Carga una cola guardada y deja la pista actual en pausa en <paramref name="position"/>.</summary>
    public void Restore(IReadOnlyList<TrackRow> inPlayOrder, int pos, bool shuffle, RepeatMode repeat, TimeSpan position)
    {
        Queue.Restore(inPlayOrder, pos, shuffle, repeat);
        if (!OpenCurrent()) return;
        if (position > TimeSpan.Zero) { if (_pending is { } p) _pending = p with { Seek = position }; else engine.Seek(position); }
        SetPlaying(false);
    }

    public void Toggle()
    {
        if (Queue.Current is null) return;
        if (engine.State == PlayerState.Ended) { OpenCurrent(); SetPlaying(true); return; }
        SetPlaying(!IsPlaying);
    }

    public void Seek(TimeSpan to) => engine.Seek(to);

    public bool Next()
    {
        if (!Queue.MoveNext()) { return false; }
        return GoCurrent();
    }

    /// <summary>Con más de 3 s reproducidos vuelve al inicio de la pista; si no, a la anterior.</summary>
    public bool Previous()
    {
        if ((engine.Now?.Position ?? TimeSpan.Zero) > TimeSpan.FromSeconds(3)) { engine.Seek(TimeSpan.Zero); return true; }
        return Queue.MovePrevious() ? GoCurrent() : false;
    }

    public bool JumpTo(int orderPos) => Queue.MoveTo(orderPos) && GoCurrent();

    /// <summary>Cambia repetir/aleatorio/quitar y vuelve a precargar la siguiente según el nuevo orden.</summary>
    public void QueueChanged() { if (Queue.Current is not null) PreloadNext(); }

    // ---- edición de la cola ----
    /// <summary>Al final de la cola; si estaba vacía empieza a sonar.</summary>
    public void Enqueue(TrackRow t)
    {
        if (Queue.Count == 0) { Play([t]); return; }
        Queue.Add(t); PreloadNext();
    }

    public void PlayNext(TrackRow t)
    {
        if (Queue.Count == 0) { Play([t]); return; }
        Queue.PlayNext(t); PreloadNext();
    }

    /// <summary>Quita de la cola; si era la que suena, pasa a la siguiente (o se detiene si no queda nada).</summary>
    public void RemoveAt(int orderPos)
    {
        var wasPlaying = IsPlaying;
        if (!Queue.RemoveAt(orderPos)) { PreloadNext(); return; }
        if (Queue.Current is null) { SetPlaying(false); TrackChanged?.Invoke(null); return; }
        if (OpenCurrent()) SetPlaying(wasPlaying);
    }

    public void Move(int from, int to) { if (Queue.Move(from, to)) PreloadNext(); }

    public void ClearQueue() { Queue.KeepCurrentOnly(); PreloadNext(); }

    public void Tick()
    {
        if (_pending is not null) { TickPending(); return; }
        if (_prefetch is { Task.IsCompleted: true } pf)
        {
            _prefetch = null;
            if (pf.Task.IsCompletedSuccessfully && ReferenceEquals(Queue.PeekNext(), pf.Track)) PreloadNext();
        }
        if (engine.Now is not { } now) return;
        if (now.Serial != _curSerial)
        {
            if (now.Serial != _nextSerial) return;   // serial viejo: lo ignoramos
            _curSerial = _nextSerial;
            if (Queue.AdvanceAuto()) { _counted = false; TrackChanged?.Invoke(Queue.Current); if (Queue.Current is { } cur) TrackReady?.Invoke(cur); PreloadNext(); }
        }
        if (!_counted && Queue.Current is { } t && now.Position >= TimeSpan.FromMilliseconds(Math.Min(30_000, Math.Max(1000, t.PlayDurationMs / 2))))
        {
            _counted = true;
            if (t.Id > 0) recordPlay?.Invoke(t.Id);   // las remotas no están en la biblioteca
        }
        if (engine.State == PlayerState.Ended && IsPlaying && !_endHandled)
        {
            _endHandled = true;
            // Gapless no disponible (p. ej. falló la precarga) o fin de cola.
            if (Queue.AdvanceAuto() && OpenCurrent()) SetPlaying(true);
            else SetPlaying(false);
        }
    }

    private bool GoCurrent()
    {
        if (!OpenCurrent()) return false;
        SetPlaying(true);   // tocar "siguiente" siempre reproduce
        return true;
    }

    // Abre la pista actual; si falla pasa a la siguiente hasta agotar la cola.
    private bool OpenCurrent()
    {
        _pending = null;
        for (var tries = Queue.Count; tries > 0 && Queue.Current is { } t; tries--)
        {
            if (streams is not null && streams.IsRemote(t.Path) && !streams.TryGetReady(t.Path, out _, out _))
            {
                // Sin URL aún: pausa lo anterior, muestra la pista y resuelve en segundo plano.
                engine.Pause();
                _pending = (t, Ensure(streams, t.Path), null);
                _counted = false; _endHandled = false;
                TrackChanged?.Invoke(t);
                return true;
            }
            try
            {
                _curSerial = engine.Open(PathFor(t), Start(t), t.CueEndMs is { } e ? TimeSpan.FromMilliseconds(e) : null, Rg(t));
                _counted = false; _endHandled = false;
                TrackChanged?.Invoke(t);
                TrackReady?.Invoke(t);
                PreloadNext();
                return true;
            }
            catch (PowerBayException ex)
            {
                TrackFailed?.Invoke(t, ex.Message);
                if (!Queue.MoveNext()) break;
            }
        }
        SetPlaying(false);
        TrackChanged?.Invoke(null);
        return false;
    }

    private void TickPending()
    {
        var (t, task, seek) = _pending!.Value;
        if (!task.IsCompleted) return;
        if (!ReferenceEquals(Queue.Current, t)) { _pending = null; return; }   // el usuario ya cambió de pista
        _pending = null;
        if (task.IsCompletedSuccessfully)
        {
            try
            {
                _curSerial = engine.Open(PathFor(t), Start(t), t.CueEndMs is { } e ? TimeSpan.FromMilliseconds(e) : null, Rg(t));
                _counted = false; _endHandled = false;
                if (seek is { } s) engine.Seek(s);
                if (IsPlaying) engine.Play(); else engine.Pause();
                TrackReady?.Invoke(t);
                PreloadNext();
                return;
            }
            catch (PowerBayException ex) { TrackFailed?.Invoke(t, ex.Message); }
        }
        else TrackFailed?.Invoke(t, task.Exception?.GetBaseException().Message ?? "no se pudo resolver el audio");
        // Falló: la siguiente, como con un archivo ilegible.
        if (Queue.MoveNext() && OpenCurrent()) { if (_pending is null) { if (IsPlaying) engine.Play(); else engine.Pause(); } }
        else SetPlaying(false);
    }

    /// <summary>Ruta que entiende el core: la del archivo, o la URL directa (con sus cabeceras) de una pista remota ya resuelta.</summary>
    private string PathFor(TrackRow t)
    {
        if (streams is not null && streams.IsRemote(t.Path) && streams.TryGetReady(t.Path, out var url, out var headers))
        {
            engine.SetHttpHeaders(headers);
            return url;
        }
        return t.Path;
    }

    private void PreloadNext()
    {
        _nextSerial = 0;
        if (Queue.PeekNext() is not { } n) { engine.ClearNext(); return; }
        if (streams is not null && streams.IsRemote(n.Path) && !streams.TryGetReady(n.Path, out _, out _))
        {
            engine.ClearNext();   // se precarga cuando termine de resolverse; si no llega a tiempo, Tick abre la pista al terminar la actual
            if (_prefetch is not { } p || !ReferenceEquals(p.Track, n)) _prefetch = (n, Ensure(streams, n.Path));
            return;
        }
        try { _nextSerial = engine.SetNext(PathFor(n), Start(n), n.CueEndMs is { } e ? TimeSpan.FromMilliseconds(e) : null, Rg(n)); }
        catch (PowerBayException) { engine.ClearNext(); }   // Tick lo resuelve al terminar la actual
    }

    /// <summary>Una excepción síncrona de la fuente (p. ej. falta yt-dlp) es un fallo más de la pista, no un cierre de la app.</summary>
    private static Task Ensure(IStreamSource s, string path)
    {
        try { return s.EnsureAsync(path); } catch (Exception ex) { return Task.FromException(ex); }
    }

    private static ReplayGainTags? Rg(TrackRow t) => ReplayGainTags.From(t.RgTrackGainDb, t.RgTrackPeak, t.RgAlbumGainDb, t.RgAlbumPeak);

    private static TimeSpan? Start(TrackRow t) => t.CueStartMs > 0 ? TimeSpan.FromMilliseconds(t.CueStartMs) : null;

    private void SetPlaying(bool v)
    {
        if (_pending is null) { if (v) engine.Play(); else engine.Pause(); }   // con la pista remota pendiente solo cambia la intención
        if (IsPlaying == v) return;
        IsPlaying = v;
        StateChanged?.Invoke();
    }
}
