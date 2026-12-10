using System.Collections.ObjectModel;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PowerBay.Interop;
using PowerBay.Library;
using PowerBay.Playback;
using PowerBay.Streaming;

namespace PowerBay.App;

public enum Section { Songs, Albums, Artists, Genres, Years, Composers, Folders, Playlists, Lyrics, Sound, Visualizer, Appearance, MostPlayed, TopRated, Accounts, Spotify, Tidal }

public sealed record NavItem(Section Section, string Name);

/// <summary>Entrada de la pantalla Biblioteca: sección, icono (Segoe MDL2) y color del círculo.</summary>
public sealed record Category(NavItem Nav, string Glyph, string Color, string? Label = null)
{
    /// <summary>Texto de la fila; por defecto, el título de la sección (que también encabeza su página).</summary>
    public string Name => Label ?? Nav.Name;
    public Avalonia.Media.IBrush Brush => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(Color));
    /// <summary>Logo de marca (clave de un StreamGeometry de App.axaml) que ocupa el lugar del glifo en el encabezado de su página.</summary>
    public string? Logo { get; init; }
    public string LogoColor { get; init; } = "#CC000000";
    public double LogoSize { get; init; } = 30;
    public Avalonia.Media.Geometry? LogoGeometry => Logo is not null && Avalonia.Application.Current?.TryGetResource(Logo, null, out var g) == true ? g as Avalonia.Media.Geometry : null;
    public Avalonia.Media.IBrush LogoBrush => new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.Parse(LogoColor));
}

public sealed class TrackItem(TrackRow row, int number) : ObservableObject
{
    private Bitmap? _thumb;
    private bool _requested;
    public TrackRow Row { get; } = row;
    public int Number { get; } = number;
    public string Title => Row.Title;
    public string Artist => Row.Artist ?? "";
    public string Album => Row.Album ?? "";
    public string Subtitle => string.Join(" - ", new[] { Row.Artist, Row.Album }.Where(s => !string.IsNullOrEmpty(s)));
    public string Meta => $"{Duration} | {(RemoteTrack.IsStreamUri(Row.Path) ? StreamFormat.ServiceLabel(Row.Codec) : Row.Codec.ToLowerInvariant())}";
    /// <summary>Se pide al dibujar la fila y llega después: las listas virtualizadas solo cargan lo visible.</summary>
    public Bitmap? Thumb
    {
        get
        {
            if (!_requested) { _requested = true; _ = LoadThumb(); }
            return _thumb;
        }
    }
    private async Task LoadThumb() { _thumb = await CoverCache.GetAsync(Row); OnPropertyChanged(nameof(Thumb)); }
    public string Duration => Fmt(TimeSpan.FromMilliseconds(Row.PlayDurationMs));
    public static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
}

// Progress<T> publica de forma asíncrona y puede pisar el mensaje final; este encola en el hilo de UI en orden.
sealed class UiProgress(Action<ScanProgress> a) : IProgress<ScanProgress>
{
    public void Report(ScanProgress v) => Dispatcher.UIThread.Post(() => a(v));
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly LibraryRepo _repo;
    private readonly Scanner _scanner;
    private readonly SettingsStore _settings;
    internal SettingsStore Settings => _settings;
    private readonly PlaylistStore _playlists;
    private long? _openPlaylist;                  // lista cuyas pistas se están viendo
    private readonly Player? _player;
    private readonly PlaybackController? _pc;
    private readonly DispatcherTimer _timer;
    private Section? _groupSection;                // sección cuyos grupos se están viendo / de la que se entró
    private int _coverGen;
    private CancellationTokenSource? _waveCts;
    private CancellationTokenSource? _searchCts;
    private bool _suppressSourceReset;
    private SearchFilter? _searchGroupKind;
    private IReadOnlyList<RemoteAlbum> _searchAlbums = [];
    private IReadOnlyList<RemoteArtist> _searchArtists = [];
    private IReadOnlyList<RemotePlaylist> _searchPlaylists = [];
    private string _lastSearchHeader = "";

    public ObservableCollection<NavItem> Nav { get; } =
    [
        new(Section.Songs, Loc.T("Canciones")), new(Section.Albums, Loc.T("Álbumes")), new(Section.Artists, Loc.T("Artistas")),
        new(Section.Genres, Loc.T("Géneros")), new(Section.Years, Loc.T("Años")), new(Section.Composers, Loc.T("Compositores")), new(Section.Folders, Loc.T("Carpetas")), new(Section.Playlists, Loc.T("Listas")), new(Section.Lyrics, Loc.T("Letras y marcadores")), new(Section.Sound, Loc.T("Sonido")), new(Section.Visualizer, Loc.T("Visualizador")), new(Section.Appearance, Loc.T("Apariencia")), new(Section.Accounts, Loc.T("Cuentas")), new(Section.Spotify, "Spotify"), new(Section.Tidal, "TIDAL"), new(Section.MostPlayed, Loc.T("Más reproducidas")), new(Section.TopRated, Loc.T("Mejor valoradas")),
    ];
    private NavItem N(Section s) => Nav.First(n => n.Section == s);
    /// <summary>Pantalla "Biblioteca": una fila por categoría, con su círculo de color. Spotify y TIDAL van como botones junto al título.</summary>
    public IReadOnlyList<Category> Categories => field ??=
    [
        new(N(Section.Songs), "", "#6E7FD8"), new(N(Section.Folders), "", "#D8A24E"), new(N(Section.Albums), "", "#58B3A0"),
        new(N(Section.Artists), "", "#D86E8A"), new(N(Section.Genres), "", "#9A7FD8"), new(N(Section.Years), "", "#6EB5D8"),
        new(N(Section.Composers), "", "#B5C95A"), new(N(Section.Playlists), "", "#D8805A"),
        new(N(Section.MostPlayed), "", "#D8C25A"), new(N(Section.TopRated), "", "#E0707A"),
    ];
    /// <summary>Entradas de la pestaña "Menú": lo que no es biblioteca ni sonido, y las cuentas en línea.</summary>
    public IReadOnlyList<Category> MenuItems => field ??=
    [
        new(N(Section.Lyrics), "", "#6E7FD8"), new(N(Section.Visualizer), "", "#58B3A0"), new(N(Section.Appearance), "", "#D8A24E"),
        new(N(Section.Accounts), "\uE77B", "#B5C95A", Loc.T("Cuentas (Spotify, TIDAL)")),
    ];
    /// <summary>Icono y color de las páginas de listas de Spotify y TIDAL; se entra desde los botones de la Biblioteca o desde Cuentas.</summary>
    private IReadOnlyList<Category> RemoteCategories => field ??=
    [
        // el ícono de Spotify ya es un círculo: va solo, en su verde y a tamaño completo; el de TIDAL, en negro sobre blanco
        new(N(Section.Spotify), "\uE8D6", "#00000000") { Logo = "SpotifyLogo", LogoColor = "#1ED760", LogoSize = 62 },
        new(N(Section.Tidal), "\uE8D6", "#FFFFFF") { Logo = "TidalLogo", LogoColor = "#000000", LogoSize = 32 },
    ];
    public ObservableCollection<TrackItem> Tracks { get; } = [];
    public ObservableCollection<GroupRow> Groups { get; } = [];
    public ObservableCollection<TrackItem> Queue { get; } = [];

    [ObservableProperty] private NavItem? _selectedNav;
    [ObservableProperty] private string _header = Loc.T("Canciones");
    [ObservableProperty] private bool _showGroups;
    [ObservableProperty] private bool _canGoBack;
    [ObservableProperty] private string _searchText = "";
    public IReadOnlyList<SearchSourceOption> SearchSources { get; } =
    [
        new(SearchSource.Local, Loc.T("Local")),
        new(SearchSource.Spotify, "Spotify"),
        new(SearchSource.Tidal, "TIDAL"),
        new(SearchSource.YouTube, "YouTube"),
    ];
    [ObservableProperty] private SearchSourceOption _selectedSource;
    [ObservableProperty] private SearchFilter _selectedFilter = SearchFilter.Tracks;
    public bool IsLocalSource => SelectedSource.Source == SearchSource.Local;
    public bool IsFilterTracks => SelectedFilter == SearchFilter.Tracks;
    public bool IsFilterAlbums => SelectedFilter == SearchFilter.Albums;
    public bool IsFilterArtists => SelectedFilter == SearchFilter.Artists;
    public bool IsFilterPlaylists => SelectedFilter == SearchFilter.Playlists;
    public bool ShowSearchFilters => SelectedSource.Source != SearchSource.Local || !string.IsNullOrWhiteSpace(SearchText);
    public bool ShowNonTrackFilters => SelectedSource.Source != SearchSource.YouTube;
    public string EmptyText => IsLocalSource ? Loc.T("No hay nada para mostrar.\nUsá «+ Carpeta» para escanear tu música.") : (string.IsNullOrEmpty(Status) ? Loc.T("Sin resultados en línea.") : "");
    [ObservableProperty] private string _status = "";
    partial void OnStatusChanged(string value) => OnPropertyChanged(nameof(EmptyText));
    [ObservableProperty] private bool _scanning;
    [ObservableProperty] private bool _showQueue;
    [ObservableProperty] private bool _isEmpty;
    [ObservableProperty] private bool _showSound;
    [ObservableProperty] private bool _showAppearance;
    [ObservableProperty] private bool _showAccounts;
    [ObservableProperty] private bool _showHome;
    [ObservableProperty] private bool _showMenu;
    [ObservableProperty] private string _headerGlyph = "";
    [ObservableProperty] private string _headerColor = "#6E7FD8";
    /// <summary>Categoría con logo de marca (Spotify, TIDAL) cuya página está abierta; null en las demás, que usan <see cref="HeaderGlyph"/>.</summary>
    [ObservableProperty] private Category? _headerLogo;
    /// <summary>Pestaña inferior activa: 0 biblioteca, 1 sonido, 2 búsqueda, 3 menú.</summary>
    [ObservableProperty] private int _tab;
    public bool IsTabLibrary => Tab == 0;
    public bool IsTabSound => Tab == 1;
    public bool IsTabSearch => Tab == 2;
    public bool IsTabMenu => Tab == 3;
    partial void OnTabChanged(int value) { OnPropertyChanged(nameof(IsTabLibrary)); OnPropertyChanged(nameof(IsTabSound)); OnPropertyChanged(nameof(IsTabSearch)); OnPropertyChanged(nameof(IsTabMenu)); }
    [ObservableProperty] private bool _showVisualizer;
    [ObservableProperty] private bool _showLyrics;
    [ObservableProperty] private bool _showPlaylistTools;
    [ObservableProperty] private string _newPlaylistName = "";
    public bool ShowLibrary => !ShowSound && !ShowVisualizer && !ShowLyrics && !ShowAppearance && !ShowAccounts && !ShowHome && !ShowMenu;
    partial void OnShowHomeChanged(bool value) => OnPropertyChanged(nameof(ShowLibrary));
    partial void OnShowMenuChanged(bool value) => OnPropertyChanged(nameof(ShowLibrary));
    partial void OnShowAppearanceChanged(bool value) => OnPropertyChanged(nameof(ShowLibrary));
    partial void OnShowAccountsChanged(bool value) => OnPropertyChanged(nameof(ShowLibrary));
    partial void OnShowSoundChanged(bool value) => OnPropertyChanged(nameof(ShowLibrary));
    partial void OnShowLyricsChanged(bool value) => OnPropertyChanged(nameof(ShowLibrary));
    partial void OnShowVisualizerChanged(bool value) { OnPropertyChanged(nameof(ShowLibrary)); Visual.Run(value); }
    public LyricsViewModel Lyrics { get; }
    public SoundViewModel Sound { get; }
    public AppearanceViewModel Appearance { get; }
    /// <summary>Cuentas de Spotify y TIDAL (credenciales, sesión y listas).</summary>
    public AccountsViewModel Accounts { get; }
    public VisualizerViewModel Visual { get; }

    [ObservableProperty] private string _nowTitle = Loc.T("Nada en reproducción");
    [ObservableProperty] private string _nowArtist = "";
    [ObservableProperty] private string _nowFormat = "";
    // Me gusta = 5, no me gusta = 1, sin valorar = 0 (misma escala 0..5 de la biblioteca).
    [ObservableProperty] private int _nowRating;
    private readonly Dictionary<long, int> _rated = [];   // valoraciones hechas en esta sesión (las filas en cola son inmutables)
    private long _nowId;
    /// <summary>Búsqueda y reproducción de pistas en línea (yt-dlp); se crea antes del reproductor.</summary>
    public OnlineService Online { get; }
    private int RatingOf(TrackRow r) => _rated.TryGetValue(r.Id, out var v) ? v : r.Rating;
    public bool Liked => NowRating >= 4;
    public bool Disliked => NowRating is > 0 and < 3;
    public string LikeGlyph => Liked ? "" : "";
    public string DislikeGlyph => "";   // el estado activo lo marca el círculo blanco
    partial void OnNowRatingChanged(int value) { foreach (var n in new[] { nameof(Liked), nameof(Disliked), nameof(LikeGlyph), nameof(DislikeGlyph) }) OnPropertyChanged(n); }
    private void Rate(int v)
    {
        if (_nowId == 0) return;
        var nv = NowRating == v ? 0 : v;
        _repo.SetRating(_nowId, nv); _rated[_nowId] = nv; NowRating = nv;
    }
    [RelayCommand] private void Like() => Rate(5);
    [RelayCommand] private void Dislike() => Rate(1);

    // ---- temporizador de sueño ----
    private DateTime? _sleepAt;
    private bool _sleepAtEnd;
    private double _fadeBase = -1, _lastPos, _lastDur;
    [ObservableProperty] private string _sleepText = "";
    public bool SleepActive => _sleepAt is not null || _sleepAtEnd;
    /// <summary>minutos &gt; 0: dentro de ese plazo; 0: al terminar la pista actual; &lt; 0: desactivar.</summary>
    public void SetSleep(int minutes)
    {
        RestoreFade();
        _sleepAt = minutes > 0 ? DateTime.UtcNow.AddMinutes(minutes) : null;
        _sleepAtEnd = minutes == 0;
        SleepText = minutes == 0 ? "fin" : "";
        OnPropertyChanged(nameof(SleepActive));
    }
    private void RestoreFade() { if (_fadeBase >= 0 && _player is not null) _player.Volume = (float)Volume; _fadeBase = -1; }
    private void SleepTick()
    {
        if (_sleepAt is { } at)
        {
            var left = at - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) { Pause(); SetSleep(-1); return; }
            SleepText = TrackItem.Fmt(left);
            if (left < TimeSpan.FromSeconds(10) && _player is not null)   // baja el volumen en los últimos 10 s
            {
                _fadeBase = Volume;
                _player.Volume = (float)(Volume * left.TotalSeconds / 10);
            }
        }
        else if (_sleepAtEnd && _pc?.IsPlaying == true && DurationMs - PositionMs < 300) { Pause(); SetSleep(-1); }
    }
    [ObservableProperty] private Bitmap? _cover;
    public byte[]? CoverBytes { get; private set; }
    [ObservableProperty] private double _positionMs;
    [ObservableProperty] private double _durationMs = 1;
    [ObservableProperty] private string _positionText = "0:00";
    [ObservableProperty] private string _durationText = "0:00";
    [ObservableProperty] private bool _isPlaying;
    [ObservableProperty] private bool _shuffle;
    [ObservableProperty] private RepeatMode _repeat;
    [ObservableProperty] private double _volume = 0.8;

    public string PlayGlyph => IsPlaying ? "" : "";
    public string RepeatGlyph => Repeat == RepeatMode.One ? "" : "";
    public bool RepeatOn => Repeat != RepeatMode.Off;
    [ObservableProperty] private IReadOnlyList<double>? _waveform;
    public double Progress => Math.Clamp(PositionMs / Math.Max(1, DurationMs), 0, 1);
    partial void OnPositionMsChanged(double value) => OnPropertyChanged(nameof(Progress));
    partial void OnDurationMsChanged(double value) => OnPropertyChanged(nameof(Progress));
    public bool Seeking { get; set; }
    public string DataDir { get; } = "";
    public Player? Engine => _player;

    public MainViewModel()
    {
        var dir = Environment.GetEnvironmentVariable("POWERBAY_DATA")
                  ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PowerBay");
        Directory.CreateDirectory(dir);
        DataDir = dir;
        var db = LibraryDb.Open(Path.Combine(dir, "library.db"));
        _repo = new LibraryRepo(db);
        _scanner = new Scanner(db);
        _settings = new SettingsStore(db);
        _selectedSource = SearchSources[0];
        Accounts = new AccountsViewModel(_settings);
        Online = new OnlineService(() => _settings.Get("ytdlp.path"), Accounts);
        Online.StatusNotice += msg => Dispatcher.UIThread.Post(() => Status = msg);
        CoverCache.RemoteCover = Online.CoverAsync;
        _playlists = new PlaylistStore(db, _repo);
        var lrcHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        Lyrics = new LyricsViewModel(_playlists, new LyricsResolver(new LrcLibClient(lrcHttp), Accounts.ServiceOf, PowerBay.Library.Lyrics.LoadRaw, Path.Combine(dir, "lyrics")));
        Volume = double.TryParse(Environment.GetEnvironmentVariable("POWERBAY_VOLUME"), System.Globalization.CultureInfo.InvariantCulture, out var v0)
            ? v0 : _settings.GetDouble("volume", 0.8);
        Shuffle = _settings.GetBool("shuffle", false);
        Repeat = Enum.TryParse<RepeatMode>(_settings.Get("repeat"), out var rm) ? rm : RepeatMode.Off;

        try
        {
            _player = new Player { Volume = (float)Volume };
            _pc = new PlaybackController(_player, id => _repo.RecordPlay(id), Online);
            _pc.Queue.Repeat = Repeat; _pc.Queue.Shuffle = Shuffle;
            _pc.TrackChanged += OnTrackChanged;
            _pc.TrackReady += OnTrackReady;
            _pc.StateChanged += () => IsPlaying = _pc.IsPlaying;
            _pc.TrackFailed += (t, m) => Status = Loc.F("No se pudo abrir «{0}»: {1}", t.Title, m);
        }
        catch (Exception ex) { Status = Loc.T("Sin salida de audio: ") + ex.Message; }

        Visual = new VisualizerViewModel(_player);
        Appearance = new AppearanceViewModel(_settings);
        Sound = new SoundViewModel(_player, _player, _settings, new EqPresetStore(db));
        Sound.PullVolume(Volume); Sound.VolumeSink = v => Volume = v;
        RestoreQueue();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => OnTick());
        _timer.Start();
        SelectedNav = Nav[0];
    }

    // ---- persistencia ----
    private void RestoreQueue()
    {
        if (_pc is null || Environment.GetEnvironmentVariable("POWERBAY_NO_RESTORE") == "1") return;
        try
        {
            if (_settings.LoadQueue() is not { } q) return;
            var byId = _repo.TracksByIds(q.TrackIds).ToDictionary(x => x.Id);
            var rows = q.TrackIds.Where(byId.ContainsKey).Select(i => byId[i]).ToList();   // pistas borradas se omiten
            if (rows.Count == 0) return;
            var cur = Math.Min(q.Current, rows.Count - 1);
            _pc.Restore(rows, cur, Shuffle, Repeat, TimeSpan.FromMilliseconds(q.PositionMs));
            RefreshQueue();
        }
        catch (Exception ex) { Status = Loc.T("No se pudo restaurar la cola: ") + ex.Message; }
    }

    public void SaveState()
    {
        try
        {
            _settings.SetDouble("volume", Volume);
            _settings.SetBool("shuffle", Shuffle);
            _settings.Set("repeat", Repeat.ToString());
            if (_pc?.Queue is { Count: > 0 } q && q.Items.Any(x => x.Id > 0))   // las pistas en línea no se guardan: no están en la biblioteca
                _settings.SaveQueue(new SavedQueue(q.Items.Where(x => x.Id > 0).Select(x => x.Id).ToList(), q.Items.Take(q.Position).Count(x => x.Id > 0),
                    (long)(_pc.Now?.Position.TotalMilliseconds ?? 0), Repeat.ToString().ToLowerInvariant(), Shuffle));
        }
        catch { /* al cerrar no se puede avisar; se pierde solo el último estado */ }
    }

    // ---- navegación ----
    /// <summary>Abre una sección aunque ya sea la seleccionada (el cambio de SelectedNav no se dispara en ese caso).</summary>
    [RelayCommand]
    private void OpenSection(Category c)
    {
        if (SelectedNav == c.Nav) LoadSection(c.Nav.Section); else SelectedNav = c.Nav;
    }

    [RelayCommand] private void OpenSound() { var n = N(Section.Sound); if (SelectedNav == n) LoadSection(n.Section); else SelectedNav = n; }

    public string[] Alphabet { get; } = ["#", ..Enumerable.Range('A', 26).Select(c => ((char)c).ToString())];

    [RelayCommand] private void OpenVisualizer() { var n = N(Section.Visualizer); if (SelectedNav == n) LoadSection(n.Section); else SelectedNav = n; }
    [RelayCommand] private void OpenLyrics() { var n = N(Section.Lyrics); if (SelectedNav == n) LoadSection(n.Section); else SelectedNav = n; }

    [RelayCommand]
    private void GoHome()
    {
        ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = ShowMenu = false;
        ShowHome = true; Tab = 0; Header = Loc.T("Biblioteca"); HeaderLogo = null; CanGoBack = false; HeaderGlyph = ""; HeaderColor = "#6E7FD8";
    }

    [RelayCommand]
    private void GoMenu()
    {
        ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = ShowHome = false;
        ShowMenu = true; Tab = 3; Header = Loc.T("Menú"); HeaderLogo = null; CanGoBack = false; HeaderGlyph = ""; HeaderColor = "#9A7FD8";
    }

    /// <summary>La pestaña Buscar lleva a Canciones; la ventana pone el foco en el cuadro de búsqueda.</summary>
    public event Action? FocusSearchRequested;
    [RelayCommand]
    private void GoSearch()
    {
        if (SelectedSource.Source == SearchSource.Local)
        {
            var n = N(Section.Songs);
            if (SelectedNav == n) LoadSection(n.Section); else SelectedNav = n;
        }
        else
        {
            ShowHome = ShowMenu = ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = false;
        }
        Tab = 2;
        FocusSearchRequested?.Invoke();
    }

    /// <summary>Salta ±segundos (los botones pequeños del transporte).</summary>
    [RelayCommand] private void SeekBy(string seconds) => SeekTo(Math.Clamp(PositionMs + double.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture) * 1000, 0, DurationMs));

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value is null) return;
        if (value.Section is not (Section.Spotify or Section.Tidal))
        {
            _suppressSourceReset = true;
            SelectedSource = SearchSources[0];
            _suppressSourceReset = false;
        }
        SearchText = "";
        LoadSection(value.Section);
    }

    private void LoadSection(Section s)
    {
        ShowHome = false; ShowMenu = false;
        _searchGroupKind = null;
        var cat = Categories.Concat(MenuItems).Concat(RemoteCategories).FirstOrDefault(c => c.Nav.Section == s);
        HeaderGlyph = cat?.Glyph ?? (s == Section.Sound ? "" : ""); HeaderColor = cat?.Color ?? (s == Section.Sound ? "#3DDC3D" : "#6E7FD8");
        HeaderLogo = cat?.Logo is null ? null : cat;
        Tab = s switch { Section.Sound => 1, Section.Lyrics or Section.Visualizer or Section.Appearance or Section.Accounts => 3, _ => 0 };
        ShowAppearance = s == Section.Appearance;
        ShowAccounts = s == Section.Accounts;
        ShowSound = s == Section.Sound;
        ShowVisualizer = s == Section.Visualizer;
        ShowLyrics = s == Section.Lyrics;
        _openPlaylist = null;
        ShowPlaylistTools = s == Section.Playlists;
        Header = Nav.First(n => n.Section == s).Name;
        CanGoBack = false;
        if (ShowSound || ShowVisualizer || ShowLyrics || ShowAppearance || ShowAccounts) return;
        if (s is Section.Spotify or Section.Tidal)
        {
            _suppressSourceReset = true;
            SelectedSource = SearchSources.First(x => x.Source == (s == Section.Spotify ? SearchSource.Spotify : SearchSource.Tidal));
            _suppressSourceReset = false;
            _groupSection = s;
            _ = LoadRemoteLists(s);
            return;
        }
        if (s == Section.MostPlayed) { _groupSection = null; ShowTracks(_repo.Tracks(new TrackFilter(Sort: TrackSort.MostPlayed, OnlyPlayed: true))); return; }
        if (s == Section.TopRated) { _groupSection = null; ShowTracks(_repo.Tracks(new TrackFilter(Sort: TrackSort.TopRated, OnlyRated: true)).Where(r => RatingOf(r) >= 4).ToList()); return; }
        if (s == Section.Songs) { _groupSection = null; ShowTracks(_repo.Tracks(new TrackFilter(Sort: TrackSort.Title))); return; }
        _groupSection = s;
        IReadOnlyList<GroupRow> g = s switch
        {
            Section.Albums => _repo.Albums(), Section.Artists => _repo.Artists(), Section.Genres => _repo.Genres(),
            Section.Years => _repo.Years(), Section.Composers => _repo.Composers(),
            Section.Playlists => _playlists.List().Select(p => new GroupRow(p.Id, p.Name, p.Count)).ToList(),
            _ => _repo.FoldersFlat(),
        };
        Groups.Clear(); foreach (var r in g) Groups.Add(r);
        ShowGroups = true; IsEmpty = Groups.Count == 0;
    }

    // ---- Spotify / TIDAL: listas de la cuenta ----
    private IReadOnlyList<RemoteList> _remoteLists = [];
    private IMusicService? ServiceOf(Section? s) => s switch { Section.Spotify => Accounts.Spotify.Service, Section.Tidal => Accounts.Tidal.Service, _ => null };

    /// <summary>"Ver mis listas" de una cuenta conectada, desde Cuentas.</summary>
    [RelayCommand] private void OpenAccountLists(AccountViewModel a) => SelectedNav = N(a is TidalAccount ? Section.Tidal : Section.Spotify);

    private async Task LoadRemoteLists(Section s)
    {
        var svc = ServiceOf(s)!;
        if (!svc.SignedIn) { SelectedNav = N(Section.Accounts); return; }   // sin cuenta no hay nada que listar: lleva a conectarla
        Groups.Clear(); _remoteLists = []; ShowGroups = true; IsEmpty = false; Status = Loc.F("Cargando tus listas de {0}…", svc.Name);
        try
        {
            var lists = await svc.ListsAsync();
            if (_groupSection != s || SelectedNav?.Section != s) return;   // ya navegó a otra parte
            _remoteLists = lists;
            for (var i = 0; i < lists.Count; i++) Groups.Add(new GroupRow(i, lists[i].Name, lists[i].Count));
            IsEmpty = Groups.Count == 0; Status = "";
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    private async Task OpenRemoteList(GroupRow g)
    {
        var s = _groupSection;
        if (ServiceOf(s) is not { } svc || g.Id < 0 || g.Id >= _remoteLists.Count) return;
        var list = _remoteLists[(int)g.Id];
        Header = list.Name; CanGoBack = true; ShowPlaylistTools = false;
        // la vista se vacía mientras carga: si debajo seguían las listas, parecía que el doble clic no había hecho nada
        Tracks.Clear(); ShowGroups = false; IsEmpty = false;
        Status = Loc.F("Cargando «{0}»…", list.Name);
        try
        {
            var tracks = await svc.ListTracksAsync(list.Id);
            if (_groupSection != s || Header != list.Name) return;
            ShowTracks(tracks.Select(Online.Register).ToList());
            Status = tracks.Count == 0 ? Loc.T("La lista no tiene pistas que se puedan leer.") : "";
            _groupSection = s;
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    public void OpenGroup(GroupRow g)
    {
        if (_searchGroupKind is { } kind) { _ = OpenRemoteSearchGroupAsync(kind, g); return; }
        if (_groupSection is Section.Spotify or Section.Tidal) { _ = OpenRemoteList(g); return; }
        if (_groupSection == Section.Playlists)
        {
            _openPlaylist = g.Id; Header = g.Name; ShowPlaylistTools = false;
            ShowTracks(_playlists.Tracks(g.Id));
            CanGoBack = true;
            return;
        }
        var f = _groupSection switch
        {
            Section.Albums => new TrackFilter(AlbumId: g.Id), Section.Artists => new TrackFilter(ArtistId: g.Id),
            Section.Genres => new TrackFilter(GenreId: g.Id), Section.Years => new TrackFilter(Year: (int)g.Id),
            Section.Composers => new TrackFilter(ComposerId: g.Id), _ => new TrackFilter(FolderId: g.Id),
        };
        var back = _groupSection;
        Header = g.Name;
        ShowTracks(_repo.Tracks(f));
        _groupSection = back;       // para "volver"
        CanGoBack = true;
    }

    private async Task OpenRemoteSearchGroupAsync(SearchFilter kind, GroupRow g)
    {
        var idx = (int)g.Id;
        Tracks.Clear(); ShowGroups = false; IsEmpty = false;
        Header = g.Name; CanGoBack = true; Status = Loc.F("Cargando «{0}»…", g.Name);
        try
        {
            IReadOnlyList<TrackRow> rows = kind switch
            {
                SearchFilter.Albums when idx >= 0 && idx < _searchAlbums.Count => await Online.AlbumTracksAsync(_searchAlbums[idx]),
                SearchFilter.Artists when idx >= 0 && idx < _searchArtists.Count => await Online.ArtistTracksAsync(_searchArtists[idx]),
                SearchFilter.Playlists when idx >= 0 && idx < _searchPlaylists.Count => await Online.PlaylistTracksAsync(_searchPlaylists[idx]),
                _ => [],
            };
            ShowTracks(rows);
            Status = rows.Count == 0 ? Loc.T("Sin pistas para mostrar.") : "";
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private void Back()
    {
        if (_searchGroupKind is { } kind && !ShowGroups)
        {
            Header = _lastSearchHeader;
            CanGoBack = false;
            ShowSearchGroups(kind);
            return;
        }
        if (_groupSection is { } s) LoadSection(s);
    }

    partial void OnSelectedFilterChanged(SearchFilter value)
    {
        OnPropertyChanged(nameof(IsFilterTracks));
        OnPropertyChanged(nameof(IsFilterAlbums));
        OnPropertyChanged(nameof(IsFilterArtists));
        OnPropertyChanged(nameof(IsFilterPlaylists));
    }

    [RelayCommand]
    private void SetFilter(string name)
    {
        SelectedFilter = name switch
        {
            "Albums" => SearchFilter.Albums,
            "Artists" => SearchFilter.Artists,
            "Playlists" => SearchFilter.Playlists,
            _ => SearchFilter.Tracks,
        };
        _ = RunSearchAsync(immediate: true);
    }

    partial void OnSelectedSourceChanged(SearchSourceOption value)
    {
        OnPropertyChanged(nameof(IsLocalSource));
        OnPropertyChanged(nameof(ShowSearchFilters));
        OnPropertyChanged(nameof(ShowNonTrackFilters));
        OnPropertyChanged(nameof(EmptyText));
        if (value.Source == SearchSource.YouTube && SelectedFilter != SearchFilter.Tracks)
            SelectedFilter = SearchFilter.Tracks;
        if (_suppressSourceReset) return;

        _searchCts?.Cancel();
        _searchGroupKind = null;
        Tracks.Clear();
        Groups.Clear();
        _remoteLists = [];
        _searchAlbums = []; _searchArtists = []; _searchPlaylists = [];

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            _ = RunSearchAsync(immediate: true);
            return;
        }

        if (value.Source == SearchSource.Local)
        {
            LoadSection(SelectedNav?.Section is not (Section.Spotify or Section.Tidal) ? SelectedNav!.Section : Section.Songs);
            return;
        }

        ShowHome = ShowMenu = ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = false;
        CanGoBack = false;
        HeaderLogo = null;
        if (value.Source == SearchSource.Spotify)
        {
            if (Accounts.Spotify.Connected) { _groupSection = Section.Spotify; SelectedNav = N(Section.Spotify); }
            else { Header = "Spotify"; ShowGroups = false; IsEmpty = true; Status = Loc.T("Conectá tu cuenta de Spotify en Menú ▸ Cuentas para buscar aquí."); }
        }
        else if (value.Source == SearchSource.Tidal)
        {
            if (Accounts.Tidal.Connected) { _groupSection = Section.Tidal; SelectedNav = N(Section.Tidal); }
            else { Header = "TIDAL"; ShowGroups = false; IsEmpty = true; Status = Loc.T("Conectá tu cuenta de TIDAL en Menú ▸ Cuentas para buscar aquí."); }
        }
        else
        {
            Header = "YouTube"; ShowGroups = false; IsEmpty = true;
            Status = Loc.T("Escribí para buscar en YouTube.");
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(ShowSearchFilters));
        _ = RunSearchAsync(immediate: SelectedSource.Source == SearchSource.Local);
    }

    [RelayCommand]
    private Task RunSearch() => RunSearchAsync(immediate: true);

    private async Task RunSearchAsync(bool immediate)
    {
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _searchCts = cts;

        var q = SearchText.Trim();
        var src = SelectedSource.Source;
        var filter = SelectedFilter;

        if (src == SearchSource.Local)
        {
            _searchGroupKind = null;
            if (q.Length == 0)
            {
                if (SelectedNav is { } n && n.Section is not (Section.Spotify or Section.Tidal)) LoadSection(n.Section);
                else LoadSection(Section.Songs);
                return;
            }
            CanGoBack = false;
            Header = Loc.F("Resultados para «{0}»", q);
            if (filter == SearchFilter.Tracks) { ShowTracks(_repo.Search(q)); return; }
            IReadOnlyList<GroupRow> filtered = filter switch
            {
                SearchFilter.Albums => _repo.Albums().Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList(),
                SearchFilter.Artists => _repo.Artists().Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList(),
                SearchFilter.Playlists => _playlists.List().Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).Select(p => new GroupRow(p.Id, p.Name, p.Count)).ToList(),
                _ => [],
            };
            _groupSection = filter switch { SearchFilter.Albums => Section.Albums, SearchFilter.Artists => Section.Artists, _ => Section.Playlists };
            Groups.Clear(); foreach (var g in filtered) Groups.Add(g);
            ShowGroups = true; IsEmpty = Groups.Count == 0;
            return;
        }

        // Fuentes remotas: nunca muestran pistas locales.
        if (q.Length == 0)
        {
            _searchGroupKind = null;
            if (src == SearchSource.Spotify && Accounts.Spotify.Connected) { _groupSection = Section.Spotify; await LoadRemoteLists(Section.Spotify); }
            else if (src == SearchSource.Tidal && Accounts.Tidal.Connected) { _groupSection = Section.Tidal; await LoadRemoteLists(Section.Tidal); }
            else { Tracks.Clear(); Groups.Clear(); ShowGroups = false; IsEmpty = true; Status = ""; }
            return;
        }

        if (!immediate)
        {
            try { await Task.Delay(420, cts.Token); }
            catch (OperationCanceledException) { return; }
        }

        var label = SelectedSource.Label;
        Status = Loc.F("Buscando «{0}» en {1}…", q, label);
        Tracks.Clear(); Groups.Clear(); _searchGroupKind = null;
        try
        {
            var res = await Online.SearchAsync(src, q, filter, cts.Token);
            if (cts.Token.IsCancellationRequested || SearchText.Trim() != q || SelectedSource.Source != src) return;

            Header = $"{label}: «{q}»";
            _lastSearchHeader = Header;
            CanGoBack = false;
            HeaderLogo = src switch
            {
                SearchSource.Spotify => RemoteCategories[0],
                SearchSource.Tidal => RemoteCategories[1],
                _ => null,
            };
            if (filter == SearchFilter.Tracks || src == SearchSource.YouTube)
            {
                ShowTracks(res.Tracks.Select(Online.Register).ToList());
                Status = Tracks.Count == 0 ? Loc.T("Sin resultados en línea.") : "";
                return;
            }

            _searchAlbums = res.Albums;
            _searchArtists = res.Artists;
            _searchPlaylists = res.Playlists;
            _searchGroupKind = filter;
            ShowSearchGroups(filter);
            Status = Groups.Count == 0 ? Loc.T("Sin resultados en línea.") : "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status = ex.Message; IsEmpty = true; }
    }

    private void ShowSearchGroups(SearchFilter filter)
    {
        Groups.Clear();
        switch (filter)
        {
            case SearchFilter.Albums:
                for (var i = 0; i < _searchAlbums.Count; i++)
                {
                    var a = _searchAlbums[i];
                    var extra = string.Join(" · ", new[] { a.Artist, a.Year?.ToString() }.Where(s => !string.IsNullOrEmpty(s)));
                    Groups.Add(new GroupRow(i, a.Title, a.TrackCount, extra));
                }
                break;
            case SearchFilter.Artists:
                for (var i = 0; i < _searchArtists.Count; i++)
                    Groups.Add(new GroupRow(i, _searchArtists[i].Name, 0));
                break;
            case SearchFilter.Playlists:
                for (var i = 0; i < _searchPlaylists.Count; i++)
                {
                    var p = _searchPlaylists[i];
                    Groups.Add(new GroupRow(i, p.Name, p.TrackCount, p.Owner));
                }
                break;
        }
        ShowGroups = true;
        IsEmpty = Groups.Count == 0;
    }

    private void ShowTracks(IReadOnlyList<TrackRow> rows)
    {
        Tracks.Clear();
        var i = 1; foreach (var r in rows) Tracks.Add(new TrackItem(r, i++));
        ShowGroups = false; IsEmpty = Tracks.Count == 0;
    }

    // ---- listas y cola ----
    public IReadOnlyList<PlaylistRow> PlaylistList() => _playlists.List();
    public bool InPlaylist => _openPlaylist is not null;

    [RelayCommand]
    private void CreatePlaylist()
    {
        if (string.IsNullOrWhiteSpace(NewPlaylistName)) return;
        _playlists.Create(NewPlaylistName); NewPlaylistName = "";
        LoadSection(Section.Playlists);
    }

    public long CreatePlaylistNamed(string name) => _playlists.Create(name);
    public void AddToPlaylist(long playlistId, IEnumerable<TrackItem> items) { _playlists.Add(playlistId, items.Select(i => i.Row.Id).Where(id => id > 0)); Status = Loc.T("Agregado a la lista"); }   // las pistas en línea (id 0) no están en la biblioteca
    public void RemoveFromPlaylist(TrackItem t)
    {
        if (_openPlaylist is not { } id) return;
        _playlists.RemoveAt(id, Tracks.IndexOf(t));
        ShowTracks(_playlists.Tracks(id));
    }
    public void DeletePlaylist(GroupRow g) { if (_groupSection == Section.Playlists && !InPlaylist) { _playlists.Delete(g.Id); LoadSection(Section.Playlists); } }
    public void EnqueueTracks(IEnumerable<TrackItem> items) { foreach (var i in items) _pc?.Enqueue(i.Row); RefreshQueue(); }
    public void PlayNextTracks(IEnumerable<TrackItem> items) { foreach (var i in items.Reverse()) _pc?.PlayNext(i.Row); RefreshQueue(); }
    public void RemoveFromQueue(int i) { _pc?.RemoveAt(i); RefreshQueue(); }
    public void MoveInQueue(int i, int delta) { _pc?.Move(i, i + delta); RefreshQueue(); }
    [RelayCommand] private void ClearQueue() { _pc?.ClearQueue(); RefreshQueue(); }
    [RelayCommand] private void AddBookmark() { if (_pc?.Now is { } n) Lyrics.AddBookmark(n.Position); }
    public void SeekToBookmark(BookmarkItem b) => SeekTo(b.Row.PositionMs);

    /// <summary>Vuelve a leer la sección actual; si cambiaron etiquetas, reescanea las carpetas raíz (el escaneo es incremental).</summary>
    public async void Refresh()
    {
        foreach (var root in _repo.Roots()) await ScanAsync(root);
    }

    // ---- escaneo ----
    public async Task ScanAsync(string folder)
    {
        if (Scanning) return;
        Scanning = true;
        string msg;
        try
        {
            // Los avances llegan encolados en el hilo de UI y pueden demorarse más que el fin del escaneo: se descartan si ya terminó.
            var prog = new UiProgress(p => { if (Scanning) Status = Loc.F("Escaneando… {0}/{1}", p.Processed, p.Total); });
            var r = await _scanner.ScanAsync(folder, prog);
            msg = Loc.F("Listo: {0} nuevas, {1} actualizadas, {2} quitadas ({3:F1} s)", r.Added, r.Updated, r.Removed, r.Elapsed.TotalSeconds);
        }
        catch (Exception ex) { msg = Loc.T("Error al escanear: ") + ex.Message; }
        Scanning = false;
        Status = msg;
        if (SelectedNav is { } n) LoadSection(n.Section);
    }

    // ---- reproducción ----
    [RelayCommand]
    private void PlayAll()
    {
        if (_pc is null || Tracks.Count == 0) return;
        Shuffle = false;
        _pc.Play(Tracks.Select(x => x.Row).ToList(), 0, false); RefreshQueue();
    }

    [RelayCommand]
    private void ShuffleAll()
    {
        if (_pc is null || Tracks.Count == 0) return;
        Shuffle = true;
        _pc.Play(Tracks.Select(x => x.Row).ToList(), Random.Shared.Next(Tracks.Count), true); RefreshQueue();
    }

    public void AutoPlayFirst() { if (Tracks.Count > 0) PlayTrack(Tracks[0]); }

    public void PlayTrack(TrackItem t)
    {
        if (_pc is null) return;
        var rows = Tracks.Select(x => x.Row).ToList();
        _pc.Play(rows, Tracks.IndexOf(t), Shuffle);
        RefreshQueue();
    }

    public void PlayQueueAt(int i) { _pc?.JumpTo(i); RefreshQueue(); }

    public void Play() { if (_pc is { IsPlaying: false }) _pc.Toggle(); }
    public void Pause() { if (_pc is { IsPlaying: true }) _pc.Toggle(); }
    [RelayCommand] private void PlayPause() => _pc?.Toggle();
    [RelayCommand] private void Next() => _pc?.Next();
    [RelayCommand] private void Previous() => _pc?.Previous();

    [RelayCommand]
    private void ToggleShuffle()
    {
        Shuffle = !Shuffle;
        if (_pc is null) return;
        _pc.Queue.Shuffle = Shuffle; _pc.QueueChanged(); RefreshQueue();
    }

    [RelayCommand]
    private void CycleRepeat()
    {
        Repeat = Repeat switch { RepeatMode.Off => RepeatMode.All, RepeatMode.All => RepeatMode.One, _ => RepeatMode.Off };
        if (_pc is null) return;
        _pc.Queue.Repeat = Repeat; _pc.QueueChanged();
        OnPropertyChanged(nameof(RepeatGlyph)); OnPropertyChanged(nameof(RepeatOn));
    }

    [RelayCommand] private void ToggleQueue() { ShowQueue = !ShowQueue; if (ShowQueue) RefreshQueue(); }

    public void SeekTo(double ms) => _pc?.Seek(TimeSpan.FromMilliseconds(ms));

    partial void OnIsPlayingChanged(bool value) => OnPropertyChanged(nameof(PlayGlyph));
    partial void OnVolumeChanged(double value) { Sound?.PullVolume(value); if (_player is not null && _fadeBase < 0) _player.Volume = (float)value; }

    private void RefreshQueue()
    {
        if (_pc is null) return;
        Queue.Clear();
        var i = 1; foreach (var r in _pc.Queue.Items) Queue.Add(new TrackItem(r, i++));
    }

    private void OnTick()
    {
        if (_pc is null) return;
        try { _pc.Tick(); } catch (Exception ex) { Status = ex.Message; }
        SleepTick();
        if (_pc.Now is not { } n) return;
        DurationMs = Math.Max(1, n.Duration.TotalMilliseconds);
        DurationText = TrackItem.Fmt(n.Duration);
        if (!Seeking) { PositionMs = n.Position.TotalMilliseconds; PositionText = TrackItem.Fmt(n.Position); }
        if (ShowLyrics) Lyrics.Tick(n.Position);
        _lastPos = PositionMs; _lastDur = DurationMs;
    }

    private void UpdateNowFormat(TrackRow? t)
    {
        if (t is null) { NowFormat = ""; return; }
        if (Online.IsRemote(t.Path))
        {
            var svc = RemoteTrack.ParseUri(t.Path)?.Service ?? t.Codec;
            NowFormat = StreamFormat.DescribeRemote(svc, Online.TryGetStream(t.Path));
            return;
        }
        NowFormat = string.Join("  ", new[]
        {
            t.SampleRate > 0 ? $"{t.SampleRate / 1000.0:0.#} kHz" : null,
            t.BitrateKbps is { } k ? $"{k} kbps" : null,
            t.Codec.ToUpperInvariant(),
        }.Where(x => x is not null));
    }

    private void OnTrackReady(TrackRow t)
    {
        if (!ReferenceEquals(_pc?.Current, t)) return;
        UpdateNowFormat(t);
        if (Online.IsRemote(t.Path) && Waveform is null && Online.TryGetReady(t.Path, out var streamUrl, out _))
        {
            var token = _waveCts?.Token ?? CancellationToken.None;
            _ = LoadWaveformAsync(streamUrl, 0, null, _coverGen, token);
        }
    }

    private async void OnTrackChanged(TrackRow? t)
    {
        // "Al terminar esta pista": si la pista cambió porque la anterior llegó a su fin (no por un salto manual), pausa.
        if (_sleepAtEnd && t is not null && _lastDur > 1 && _lastDur - _lastPos < 2500) { Pause(); SetSleep(-1); }
        _nowId = t?.Id ?? 0;
        NowRating = t is null ? 0 : RatingOf(t);
        NowTitle = t?.Title ?? Loc.T("Nada en reproducción");
        NowArtist = t is null ? "" : string.Join(" - ", new[] { t.Artist, t.Album }.Where(s => !string.IsNullOrEmpty(s)));
        UpdateNowFormat(t);
        IsPlaying = _pc?.IsPlaying ?? false;
        Lyrics.SetTrack(t);
        var wgen = _coverGen + 1;   // misma generación que usará la carátula
        Waveform = null;
        _waveCts?.Cancel(); _waveCts?.Dispose();
        _waveCts = new CancellationTokenSource();
        if (t is not null)
        {
            if (!Online.IsRemote(t.Path))
                _ = LoadWaveformAsync(t.Path, t.CueStartMs, t.CueEndMs, wgen, _waveCts.Token);
            else if (Online.TryGetReady(t.Path, out var streamUrl, out _))
                _ = LoadWaveformAsync(streamUrl, 0, null, wgen, _waveCts.Token);
        }
        SaveState();   // por si la app se cierra de golpe
        if (ShowQueue) RefreshQueue();
        var gen = ++_coverGen;
        if (t is null) { CoverBytes = null; Cover = null; return; }
        var bytes = Online.IsRemote(t.Path) ? await Online.CoverAsync(t.Path) : await Task.Run(() => CoverArt.Load(t.Path));
        if (gen != _coverGen) return;
        CoverBytes = bytes;
        Cover = bytes is null ? null : new Bitmap(new MemoryStream(bytes));
    }

    private async Task LoadWaveformAsync(string pathOrUrl, long cueStartMs, long? cueEndMs, int gen, CancellationToken ct)
    {
        try
        {
            var start = cueStartMs > 0 ? TimeSpan.FromMilliseconds(cueStartMs) : (TimeSpan?)null;
            var end = cueEndMs is { } e ? TimeSpan.FromMilliseconds(e) : (TimeSpan?)null;
            var peaks = await Task.Run(() => Player.Waveform(pathOrUrl, 400, start, end), ct);
            if (ct.IsCancellationRequested || gen != _coverGen) return;
            Waveform = peaks.Select(p => (double)p).ToArray();
        }
        catch { /* sin forma de onda: la barra queda lisa */ }
    }

    public void Dispose()
    {
        _timer.Stop();
        _waveCts?.Cancel(); _waveCts?.Dispose();
        _searchCts?.Cancel(); _searchCts?.Dispose();
        SaveState();
        Sound.Persist();
        _player?.Dispose();
        Accounts.Dispose();
    }
}
