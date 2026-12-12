using System.ComponentModel;
using Avalonia.Threading;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace PowerBay.App;

/// <summary>
/// Integra con los controles de medios de Windows (SMTC): teclas multimedia, panel de volumen y pantalla de bloqueo.
/// Se obtiene el SMTC de un MediaPlayer sin fuente (truco estándar en apps de escritorio sin empaquetar).
/// </summary>
public sealed class SmtcService : IDisposable
{
    private readonly MainViewModel _vm;
    private readonly MediaPlayer _mp = new();
    private readonly SystemMediaTransportControls _s;

    public SmtcService(MainViewModel vm)
    {
        _vm = vm;
        _mp.CommandManager.IsEnabled = false;   // los botones los gestionamos nosotros
        _s = _mp.SystemMediaTransportControls;
        _s.IsEnabled = true;
        _s.IsPlayEnabled = _s.IsPauseEnabled = _s.IsNextEnabled = _s.IsPreviousEnabled = true;
        _s.ButtonPressed += OnButton;
        vm.PropertyChanged += OnVm;
        Refresh();
    }

    private void OnButton(SystemMediaTransportControls _, SystemMediaTransportControlsButtonPressedEventArgs e) =>
        Dispatcher.UIThread.Post(() =>
        {
            switch (e.Button)
            {
                case SystemMediaTransportControlsButton.Play: _vm.Play(); break;
                case SystemMediaTransportControlsButton.Pause: _vm.Pause(); break;
                case SystemMediaTransportControlsButton.Stop: _vm.Pause(); break;
                case SystemMediaTransportControlsButton.Next: _vm.NextCommand.Execute(null); break;
                case SystemMediaTransportControlsButton.Previous: _vm.PreviousCommand.Execute(null); break;
            }
        });

    private void OnVm(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsPlaying) or nameof(MainViewModel.NowTitle) or nameof(MainViewModel.Cover)) Refresh();
    }

    private void Refresh()
    {
        _s.PlaybackStatus = _vm.IsPlaying ? MediaPlaybackStatus.Playing
            : _vm.NowTitle == Loc.T("Nada en reproducción") ? MediaPlaybackStatus.Stopped : MediaPlaybackStatus.Paused;
        var u = _s.DisplayUpdater;
        u.Type = MediaPlaybackType.Music;
        u.MusicProperties.Title = _vm.NowTitle;
        u.MusicProperties.Artist = _vm.NowArtist;
        u.MusicProperties.AlbumTitle = _vm.NowAlbum;
        if (_vm.CoverBytes is { } b)
        {
            var ms = new InMemoryRandomAccessStream();
            using (var w = new DataWriter(ms.GetOutputStreamAt(0))) { w.WriteBytes(b); w.StoreAsync().AsTask().Wait(); w.DetachStream(); }
            u.Thumbnail = RandomAccessStreamReference.CreateFromStream(ms);
        }
        else u.Thumbnail = null;
        u.Update();
    }

    public void Dispose()
    {
        _vm.PropertyChanged -= OnVm;
        _s.ButtonPressed -= OnButton;
        _mp.Dispose();
    }
}
