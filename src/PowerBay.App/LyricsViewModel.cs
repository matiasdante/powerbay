using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PowerBay.Library;
using PowerBay.Streaming;

namespace PowerBay.App;

public sealed record LyricItem(string Text, TimeSpan Time);
public sealed record BookmarkItem(BookmarkRow Row)
{
    public string Text => TrackItem.Fmt(TimeSpan.FromMilliseconds(Row.PositionMs));
}

/// <summary>Letra de la pista actual (sincronizada o plana, local o remota con fallback) y sus marcadores.</summary>
public sealed partial class LyricsViewModel(PlaylistStore store, LyricsResolver resolver) : ObservableObject
{
    private IReadOnlyList<LyricLine> _synced = [];
    private long? _trackId;
    private int _gen;
    private CancellationTokenSource? _cts;

    public ObservableCollection<LyricItem> Lines { get; } = [];
    public ObservableCollection<BookmarkItem> Bookmarks { get; } = [];
    [ObservableProperty] private int _currentIndex = -1;
    [ObservableProperty] private string _plain = "";
    [ObservableProperty] private string _info = Loc.T("Sin pista");

    public bool HasSynced => Lines.Count > 0;

    public async void SetTrack(TrackRow? t)
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;

        var gen = ++_gen;
        _trackId = t is { Id: > 0 } ? t.Id : null;
        Lines.Clear(); Plain = ""; CurrentIndex = -1; _synced = [];
        RefreshBookmarks();
        if (t is null) { Info = Loc.T("Sin pista"); return; }

        Info = Loc.T("Buscando letra…");
        var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var res = await resolver.ResolveAsync(t.Path, t.Title, t.Artist ?? "", t.Album, t.PlayDurationMs, cts.Token);
            if (gen != _gen) return;

            var synced = !string.IsNullOrWhiteSpace(res?.SyncedLrc) ? Lyrics.ParseLrc(res.SyncedLrc) : [];
            if (synced.Count > 0)
            {
                _synced = synced;
                foreach (var l in synced) Lines.Add(new(l.Text, l.Time));
                Info = string.IsNullOrEmpty(res?.Source)
                    ? Loc.T("Letra sincronizada")
                    : Loc.F("Letra sincronizada · {0}", res.Source);
            }
            else if (!string.IsNullOrWhiteSpace(res?.Plain))
            {
                Plain = res.Plain;
                Info = string.IsNullOrEmpty(res.Source)
                    ? Loc.T("Letra (sin sincronizar)")
                    : Loc.F("Letra (sin sincronizar) · {0}", res.Source);
            }
            else
            {
                Info = RemoteTrack.IsStreamUri(t.Path)
                    ? Loc.T("Sin letra disponible para esta pista.")
                    : Loc.T("Sin letra. Podés poner un archivo .lrc con el mismo nombre junto a la pista.");
            }
            OnPropertyChanged(nameof(HasSynced));
        }
        catch (OperationCanceledException) { }
    }

    public void Tick(TimeSpan pos)
    {
        if (_synced.Count == 0) return;
        var i = Lyrics.IndexAt(_synced, pos);
        if (i != CurrentIndex) CurrentIndex = i;
    }

    public void AddBookmark(TimeSpan pos)
    {
        if (_trackId is not { } id) return;
        store.AddBookmark(id, (long)pos.TotalMilliseconds);
        RefreshBookmarks();
    }

    public void DeleteBookmark(BookmarkItem b) { store.DeleteBookmark(b.Row.Id); RefreshBookmarks(); }

    private void RefreshBookmarks()
    {
        Bookmarks.Clear();
        if (_trackId is { } id) foreach (var b in store.Bookmarks(id)) Bookmarks.Add(new(b));
    }
}
