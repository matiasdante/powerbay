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

public enum Section { Songs, Albums, Artists, Genres, Years, Composers, Folders, Playlists, FavoritePlaylists, Lyrics, Sound, Visualizer, Appearance, MostPlayed, TopRated, Accounts, Spotify, Tidal }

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

public sealed partial class TrackItem(TrackRow row, int number, bool isFavorite = false) : ObservableObject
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
    public string SourceId => RemoteTrack.ParseUri(Row.Path)?.Service ?? "local";
    public bool IsRemote => RemoteTrack.IsStreamUri(Row.Path);
    public string SourceBadge => SourceBadgeHelper.Label(SourceId);
    public Avalonia.Media.IBrush SourceBrush => SourceBadgeHelper.Brush(SourceId);
    [ObservableProperty] private bool _isFavorite = isFavorite;
    public string FavoriteGlyph => IsFavorite ? "\uEB52" : "\uEB51";
    public Avalonia.Media.IBrush FavoriteBrush => Avalonia.Media.SolidColorBrush.Parse(IsFavorite ? "#E0707A" : "#707070");
    public string FavoriteTip => IsFavorite ? Loc.T("Quitar de Favoritas") : Loc.T("Guardar en Favoritas");
    partial void OnIsFavoriteChanged(bool value)
    {
        OnPropertyChanged(nameof(FavoriteGlyph));
        OnPropertyChanged(nameof(FavoriteBrush));
        OnPropertyChanged(nameof(FavoriteTip));
    }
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
    private string _lastSearchHeader = "";
    private readonly List<FavoriteItemEntry> _favorites = [];
    private readonly Dictionary<string, QuickAccessSnapshot> _quickAccess = new(StringComparer.OrdinalIgnoreCase);
    private FavoriteItemEntry? _currentFavoriteCtx;
    private IReadOnlyList<TrackRow>? _localPagedAll;
    private Func<int, Task<TrackRowPage>>? _remotePageLoader;
    private CancellationTokenSource? _pageCts;
    private CancellationTokenSource? _toastCts;
    public const int PageSize = 50;

    // ---- notificaciones toast (5 s con animación; se pausa al pasar el puntero o enfocar) ----
    [ObservableProperty] private string _toastMessage = "";
    [ObservableProperty] private ToastKind _toastKind = ToastKind.Info;
    [ObservableProperty] private bool _toastVisible;
    [ObservableProperty] private bool _toastPresent;
    private bool _toastHeld;
    public string ToastGlyph => ErrorLocalizer.Glyph(ToastKind);
    public Avalonia.Media.IBrush ToastAccentBrush => ErrorLocalizer.AccentBrush(ToastKind);
    partial void OnToastKindChanged(ToastKind value) { OnPropertyChanged(nameof(ToastGlyph)); OnPropertyChanged(nameof(ToastAccentBrush)); }

    public void ShowToast(string message, ToastKind kind = ToastKind.Info)
    {
        var text = ErrorLocalizer.Format(message);
        if (string.IsNullOrWhiteSpace(text)) return;
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ShowToast(message, kind));
            return;
        }
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        ToastMessage = text;
        ToastKind = kind;
        ToastPresent = true;
        ToastVisible = true;
        if (!_toastHeld)
        {
            var cts = new CancellationTokenSource();
            _toastCts = cts;
            _ = AutoDismissToastAsync(cts.Token);
        }
    }

    public void SetToastHold(bool held)
    {
        _toastHeld = held;
        if (held)
        {
            _toastCts?.Cancel();
            return;
        }
        if (ToastVisible)
        {
            _toastCts?.Cancel();
            _toastCts?.Dispose();
            var cts = new CancellationTokenSource();
            _toastCts = cts;
            _ = AutoDismissToastAsync(cts.Token, 3000);
        }
    }

    private async Task AutoDismissToastAsync(CancellationToken ct, int delayMs = 5000)
    {
        try
        {
            await Task.Delay(delayMs, ct);
            if (_toastHeld) return;
            ToastVisible = false;
            await Task.Delay(260, ct);
            if (!ct.IsCancellationRequested && !ToastVisible) ToastPresent = false;
        }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private async Task DismissToastAsync()
    {
        _toastCts?.Cancel();
        ToastVisible = false;
        await Task.Delay(240);
        if (!ToastVisible) ToastPresent = false;
    }

    public ObservableCollection<NavItem> Nav { get; } =
    [
        new(Section.Songs, Loc.T("Canciones")), new(Section.Albums, Loc.T("Álbumes")), new(Section.Artists, Loc.T("Artistas")),
        new(Section.Genres, Loc.T("Géneros")), new(Section.Years, Loc.T("Años")), new(Section.Composers, Loc.T("Compositores")), new(Section.Folders, Loc.T("Carpetas")), new(Section.Playlists, Loc.T("Listas")), new(Section.FavoritePlaylists, Loc.T("Favoritas")), new(Section.Lyrics, Loc.T("Letras y marcadores")), new(Section.Sound, Loc.T("Sonido")), new(Section.Visualizer, Loc.T("Visualizador")), new(Section.Appearance, Loc.T("Apariencia")), new(Section.Accounts, Loc.T("Cuentas")), new(Section.Spotify, "Spotify"), new(Section.Tidal, "TIDAL"), new(Section.MostPlayed, Loc.T("Más reproducidas")), new(Section.TopRated, Loc.T("Mejor valoradas")),
    ];
    private NavItem N(Section s) => Nav.First(n => n.Section == s);
    /// <summary>Categorías unificadas de Biblioteca; se filtran dinámicamente según el segmento activo.</summary>
    public IReadOnlyList<Category> Categories => field ??=
    [
        new(N(Section.FavoritePlaylists), "", "#E0707A"),
        new(N(Section.Songs), "", "#4A90D9"), new(N(Section.Albums), "", "#45B39D"),
        new(N(Section.Artists), "", "#D86E8A"), new(N(Section.Playlists), "", "#D8805A"),
        new(N(Section.Folders), "", "#D8A24E"), new(N(Section.Genres), "", "#4EA8DE"),
        new(N(Section.Years), "", "#6EB5D8"), new(N(Section.Composers), "", "#A3C255"),
        new(N(Section.MostPlayed), "", "#D8B84E"), new(N(Section.TopRated), "", "#E0707A"),
    ];
    public ObservableCollection<Category> FilteredCategories { get; } = [];
    public ObservableCollection<QuickAccessItem> QuickAccessItems { get; } = [];
    public bool HasQuickAccess => QuickAccessItems.Count > 0;
    public bool HasFilteredCategories => FilteredCategories.Count > 0;
    public bool CurrentPlaylistCanFavorite => _currentFavoriteCtx is not null;
    public bool IsCurrentPlaylistFavorite => _currentFavoriteCtx is { } c && IsFavorite(c.Kind, c.Service, c.Id);
    public string CurrentPlaylistFavGlyph => IsCurrentPlaylistFavorite ? "\uEB52" : "\uEB51";
    public Avalonia.Media.IBrush CurrentPlaylistFavBrush => Avalonia.Media.SolidColorBrush.Parse(IsCurrentPlaylistFavorite ? "#E0707A" : "#A8A8A8");
    public string CurrentPlaylistFavTip => IsCurrentPlaylistFavorite ? Loc.T("Quitar de Favoritas") : Loc.T("Guardar en Favoritas");

    [ObservableProperty] private bool _showFavoriteTabs;
    [ObservableProperty] private FavoriteKind _selectedFavoriteTab = FavoriteKind.Playlist;
    public bool IsFavTabPlaylists => SelectedFavoriteTab == FavoriteKind.Playlist;
    public bool IsFavTabAlbums => SelectedFavoriteTab == FavoriteKind.Album;
    public bool IsFavTabArtists => SelectedFavoriteTab == FavoriteKind.Artist;
    public bool IsFavTabTracks => SelectedFavoriteTab == FavoriteKind.Track;
    partial void OnSelectedFavoriteTabChanged(FavoriteKind value)
    {
        OnPropertyChanged(nameof(IsFavTabPlaylists));
        OnPropertyChanged(nameof(IsFavTabAlbums));
        OnPropertyChanged(nameof(IsFavTabArtists));
        OnPropertyChanged(nameof(IsFavTabTracks));
    }

    public bool ShowLibrarySourceBadge => ShowLibrary && !InSearchMode && SelectedHomeSource != HomeSource.All;
    public string ActiveSourceFilterLabel => SelectedHomeSource switch
    {
        HomeSource.Local => Loc.T("Local"),
        HomeSource.Spotify => "Spotify",
        HomeSource.Tidal => "TIDAL",
        HomeSource.YouTube => "YouTube",
        _ => "",
    };
    public bool ShowAddFolderInToolbar => !InSearchMode && _groupSection is null or Section.Folders && SelectedHomeSource is HomeSource.All or HomeSource.Local;

    [ObservableProperty] private HomeSource _selectedHomeSource = HomeSource.All;
    public bool IsHomeAll => SelectedHomeSource == HomeSource.All;
    public bool IsHomeLocal => SelectedHomeSource == HomeSource.Local;
    public bool IsHomeSpotify => SelectedHomeSource == HomeSource.Spotify;
    public bool IsHomeTidal => SelectedHomeSource == HomeSource.Tidal;
    public bool IsHomeYouTube => SelectedHomeSource == HomeSource.YouTube;
    public bool ShowHomeConnectShortcut => (SelectedHomeSource == HomeSource.Spotify && !Accounts.Spotify.Connected) || (SelectedHomeSource == HomeSource.Tidal && !Accounts.Tidal.Connected) || (SelectedHomeSource == HomeSource.YouTube && !Accounts.YouTube.Connected);
    public string HomeConnectLabel => SelectedHomeSource == HomeSource.Spotify ? Loc.T("Conectar Spotify") : SelectedHomeSource == HomeSource.Tidal ? Loc.T("Conectar TIDAL") : Loc.T("Conectar YouTube");
    public bool ShowHomeYouTubeShortcut => SelectedHomeSource == HomeSource.YouTube;
    partial void OnSelectedHomeSourceChanged(HomeSource value)
    {
        OnPropertyChanged(nameof(IsHomeAll));
        OnPropertyChanged(nameof(IsHomeLocal));
        OnPropertyChanged(nameof(IsHomeSpotify));
        OnPropertyChanged(nameof(IsHomeTidal));
        OnPropertyChanged(nameof(IsHomeYouTube));
        OnPropertyChanged(nameof(ShowHomeConnectShortcut));
        OnPropertyChanged(nameof(HomeConnectLabel));
        OnPropertyChanged(nameof(ShowHomeYouTubeShortcut));
        OnPropertyChanged(nameof(ShowLibrarySourceBadge));
        OnPropertyChanged(nameof(ActiveSourceFilterLabel));
        OnPropertyChanged(nameof(ShowAddFolderInToolbar));
        RefreshHomeView();
    }
    /// <summary>Entradas de la pestaña "Menú": cuentas primero y luego herramientas y apariencia.</summary>
    public IReadOnlyList<Category> MenuItems => field ??=
    [
        new(N(Section.Accounts), "\uE77B", "#A3C255"),
        new(N(Section.Lyrics), "", "#4A90D9"),
        new(N(Section.Visualizer), "", "#45B39D"),
        new(N(Section.Appearance), "", "#D8A24E"),
    ];
    /// <summary>Icono y color de las páginas de listas de Spotify y TIDAL; se entra desde los botones de la Biblioteca o desde Cuentas.</summary>
    private IReadOnlyList<Category> RemoteCategories => field ??=
    [
        // el ícono de Spotify ya es un círculo: va solo, en su verde y a tamaño completo; el de TIDAL, en negro sobre blanco
        new(N(Section.Spotify), "\uE8D6", "#00000000") { Logo = "SpotifyLogo", LogoColor = "#1ED760", LogoSize = 62 },
        new(N(Section.Tidal), "\uE8D6", "#FFFFFF") { Logo = "TidalLogo", LogoColor = "#000000", LogoSize = 32 },
    ];
    public ObservableCollection<TrackItem> Tracks { get; } = [];
    public ObservableCollection<GroupListItem> Groups { get; } = [];
    public ObservableCollection<TrackItem> Queue { get; } = [];
    public int QueueCount => Queue.Count;
    public bool HasQueueItems => Queue.Count > 0;
    public string QueueCountText => Queue.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public string QueueA11yName => QueueCount > 0 ? Loc.F("Cola ({0})", QueueCount) : Loc.T("Cola");

    private enum NavViewKind { Home, Menu, Search, Section }
    private sealed record NavEntry(NavViewKind Kind, Section? Section = null, HomeSource HomeSource = HomeSource.All, string SearchText = "");
    private readonly Stack<NavEntry> _navHistory = new();
    private bool _isNavigatingBack;
    private bool _navInitialized;

    public bool IsMainTabRoot => ShowHome || ShowSound || ShowMenu || (InSearchMode && !CanGoBack);
    public bool CanNavigateBack => !IsMainTabRoot;
    partial void OnCanGoBackChanged(bool value) => OnPropertyChanged(nameof(CanNavigateBack));

    private NavEntry CurrentNavEntry()
    {
        if (ShowHome) return new(NavViewKind.Home, HomeSource: SelectedHomeSource);
        if (ShowMenu) return new(NavViewKind.Menu);
        if (InSearchMode) return new(NavViewKind.Search, SearchText: SearchText);
        var sec = ShowSound ? Section.Sound
            : ShowAppearance ? Section.Appearance
            : ShowAccounts ? Section.Accounts
            : ShowVisualizer ? Section.Visualizer
            : ShowLyrics ? Section.Lyrics
            : SelectedNav?.Section ?? Section.Songs;
        return new(NavViewKind.Section, sec, SelectedHomeSource);
    }

    private void PushHistory(NavEntry target)
    {
        if (!_navInitialized || _isNavigatingBack) return;
        var cur = CurrentNavEntry();
        if (cur == target) return;
        if (_navHistory.Count > 0 && _navHistory.Peek() == cur) return;
        _navHistory.Push(cur);
        if (_navHistory.Count > 32)
        {
            var trimmed = _navHistory.Take(32).Reverse().ToList();
            _navHistory.Clear();
            foreach (var item in trimmed) _navHistory.Push(item);
        }
        OnPropertyChanged(nameof(CanNavigateBack));
    }

    [ObservableProperty] private NavItem? _selectedNav;
    [ObservableProperty] private string _header = Loc.T("Canciones");
    [ObservableProperty] private bool _showGroups;
    [ObservableProperty] private bool _canGoBack;
    [ObservableProperty] private bool _inSearchMode;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private int _currentPage = 1;
    [ObservableProperty] private int _totalPages = 1;
    [ObservableProperty] private int _totalTrackCount;
    [ObservableProperty] private bool _showPagination;
    public bool HasPrevPage => CurrentPage > 1;
    public bool HasNextPage => CurrentPage < TotalPages;
    public string PageInfoText => TotalTrackCount > 0
        ? Loc.F("Página {0} de {1} ({2})", CurrentPage, TotalPages, TotalTrackCount)
        : Loc.F("Página {0}", CurrentPage);
    partial void OnCurrentPageChanged(int value) { OnPropertyChanged(nameof(HasPrevPage)); OnPropertyChanged(nameof(HasNextPage)); OnPropertyChanged(nameof(PageInfoText)); }
    partial void OnTotalPagesChanged(int value) { OnPropertyChanged(nameof(HasNextPage)); OnPropertyChanged(nameof(PageInfoText)); }
    partial void OnTotalTrackCountChanged(int value) => OnPropertyChanged(nameof(PageInfoText));

    public IReadOnlyList<SearchSourceOption> SearchSources { get; } =
    [
        new(SearchSource.All, Loc.T("Todos")),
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
    public bool ShowSearchFilters => InSearchMode;
    public bool ShowNonTrackFilters => SelectedSource.Source != SearchSource.YouTube;
    partial void OnInSearchModeChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowSearchFilters));
        OnPropertyChanged(nameof(ShowLibrarySourceBadge));
        OnPropertyChanged(nameof(ShowAddFolderInToolbar));
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(CanNavigateBack));
    }
    public string EmptyText
    {
        get
        {
            if (!string.IsNullOrEmpty(Status)) return "";
            if (_groupSection == Section.FavoritePlaylists && !InSearchMode)
                return Loc.T("No tenés favoritos guardados en esta categoría.\nTocá el corazón en cualquier canción, álbum, artista o lista.");
            if (InSearchMode && string.IsNullOrWhiteSpace(SearchText))
                return Loc.F("Escribí arriba para buscar en {0}.", SelectedSource.Label);
            if (!InSearchMode && SelectedHomeSource is HomeSource.All or HomeSource.Local && _groupSection is null or Section.Folders)
                return Loc.T("No hay nada para mostrar.\nUsá «+ Carpeta» para escanear tu música.");
            return Loc.T("No hay nada para mostrar en esta sección.");
        }
    }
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
    [ObservableProperty] private string _headerColor = "#4A90D9";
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
    [ObservableProperty] private bool _creatingPlaylist;
    public IReadOnlyList<PlaylistTargetOption> PlaylistTargets { get; } =
    [
        new(PlaylistTarget.All, Loc.T("Todas")),
        new(PlaylistTarget.Local, Loc.T("Local")),
        new(PlaylistTarget.Spotify, "Spotify"),
        new(PlaylistTarget.Tidal, "TIDAL"),
        new(PlaylistTarget.YouTube, "YouTube"),
    ];
    [ObservableProperty] private PlaylistTargetOption _selectedPlaylistTarget;
    private readonly Dictionary<string, IReadOnlyList<RemoteList>> _remotePlaylistsCache = new(StringComparer.OrdinalIgnoreCase);

    // ---- panel integrado Crear lista ----
    [ObservableProperty] private bool _showCreatePlaylist;
    [ObservableProperty] private string _cpName = "";
    [ObservableProperty] private string _cpSearch = "";
    [ObservableProperty] private PlaylistTarget _cpTarget = PlaylistTarget.All;
    [ObservableProperty] private string _cpStatus = "";
    private readonly Dictionary<string, TrackRow> _cpSelected = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<TrackRow> _cpLocalCache = [];
    private CancellationTokenSource? _cpSearchCts;
    public ObservableCollection<PickableTrackItem> CpTracks { get; } = [];
    public event Action? FocusCreatePlaylistRequested;

    public bool IsCpAll => CpTarget == PlaylistTarget.All;
    public bool IsCpLocal => CpTarget == PlaylistTarget.Local;
    public bool IsCpSpotify => CpTarget == PlaylistTarget.Spotify;
    public bool IsCpTidal => CpTarget == PlaylistTarget.Tidal;
    public bool IsCpYouTube => CpTarget == PlaylistTarget.YouTube;
    public bool ShowCpSearchButton => CpTarget != PlaylistTarget.Local;
    public string CpHint => CpTarget switch
    {
        PlaylistTarget.All => Loc.T("Mezcla canciones locales, Spotify, TIDAL y YouTube Music en una sola lista."),
        PlaylistTarget.Local => Loc.T("Solo pistas de tu biblioteca local."),
        PlaylistTarget.Spotify => Accounts.Spotify.Connected
            ? Loc.T("Se crea directo en tu cuenta de Spotify.")
            : Loc.T("Conectá tu cuenta de Spotify en Menú ▸ Cuentas para crear listas ahí."),
        PlaylistTarget.Tidal => Accounts.Tidal.Connected
            ? Loc.T("Se crea directo en tu cuenta de TIDAL.")
            : Loc.T("Conectá tu cuenta de TIDAL en Menú ▸ Cuentas para crear listas ahí."),
        PlaylistTarget.YouTube => Loc.T("Lista de canciones de YouTube Music."),
        _ => "",
    };
    public string CpCountText
    {
        get
        {
            var n = _cpSelected.Values.Count(IsCpCompatible);
            return n == 0 ? "" : n == 1 ? Loc.T("1 canción seleccionada") : Loc.F("{0} canciones seleccionadas", n);
        }
    }

    partial void OnCpTargetChanged(PlaylistTarget value)
    {
        OnPropertyChanged(nameof(IsCpAll));
        OnPropertyChanged(nameof(IsCpLocal));
        OnPropertyChanged(nameof(IsCpSpotify));
        OnPropertyChanged(nameof(IsCpTidal));
        OnPropertyChanged(nameof(IsCpYouTube));
        OnPropertyChanged(nameof(ShowCpSearchButton));
        OnPropertyChanged(nameof(CpHint));
        OnPropertyChanged(nameof(CpCountText));
        CpStatus = "";
        _ = RefreshCreatePlaylistTracksAsync(remote: false);
    }

    partial void OnCpSearchChanged(string value)
    {
        if (ShowCreatePlaylist && CpTarget is PlaylistTarget.Local or PlaylistTarget.All)
            _ = RefreshCreatePlaylistTracksAsync(remote: false);
    }

    public void OpenCreatePlaylist(PlaylistTarget? target = null, IEnumerable<TrackRow>? preselected = null)
    {
        _cpSearchCts?.Cancel();
        _cpSelected.Clear();
        if (preselected is not null)
        {
            foreach (var r in preselected)
                _cpSelected[r.Id > 0 ? $"local:{r.Id}" : r.Path] = r;
        }
        _cpLocalCache = _repo.Tracks(new TrackFilter(Sort: TrackSort.Title));
        CpName = "";
        CpSearch = "";
        CpStatus = "";
        var resolved = target ?? SelectedHomeSource switch
        {
            HomeSource.Local => PlaylistTarget.Local,
            HomeSource.Spotify => PlaylistTarget.Spotify,
            HomeSource.Tidal => PlaylistTarget.Tidal,
            HomeSource.YouTube => PlaylistTarget.YouTube,
            _ => PlaylistTarget.All,
        };
        CpTarget = resolved;
        ShowCreatePlaylist = true;
        OnPropertyChanged(nameof(CpCountText));
        _ = RefreshCreatePlaylistTracksAsync(remote: false);
        FocusCreatePlaylistRequested?.Invoke();
    }

    [RelayCommand] private void OpenCreatePlaylistDialog() => OpenCreatePlaylist();

    [RelayCommand]
    private void CloseCreatePlaylist()
    {
        _cpSearchCts?.Cancel();
        ShowCreatePlaylist = false;
    }

    [RelayCommand]
    private void SetCpTarget(string name)
    {
        CpTarget = name switch
        {
            "Local" => PlaylistTarget.Local,
            "Spotify" => PlaylistTarget.Spotify,
            "Tidal" => PlaylistTarget.Tidal,
            "YouTube" => PlaylistTarget.YouTube,
            _ => PlaylistTarget.All,
        };
    }

    [RelayCommand] private Task SearchCpTracksAsync() => RefreshCreatePlaylistTracksAsync(remote: true);

    public void ToggleCpTrack(PickableTrackItem item)
    {
        if (!IsCpCompatible(item.Row))
        {
            CpStatus = Loc.T("Esa canción no es compatible con el tipo de lista elegido.");
            return;
        }
        CpStatus = "";
        if (_cpSelected.ContainsKey(item.Key))
        {
            _cpSelected.Remove(item.Key);
            item.IsSelected = false;
        }
        else
        {
            _cpSelected[item.Key] = item.Row;
            item.IsSelected = true;
        }
        OnPropertyChanged(nameof(CpCountText));
    }

    private bool IsCpCompatible(TrackRow row) => CpTarget switch
    {
        PlaylistTarget.Local => row.Id > 0,
        PlaylistTarget.All => true,
        PlaylistTarget.Spotify => RemoteTrack.ParseUri(row.Path)?.Service == "spotify",
        PlaylistTarget.Tidal => RemoteTrack.ParseUri(row.Path)?.Service == "tidal",
        PlaylistTarget.YouTube => RemoteTrack.ParseUri(row.Path)?.Service == "yt",
        _ => true,
    };

    private async Task RefreshCreatePlaylistTracksAsync(bool remote)
    {
        _cpSearchCts?.Cancel();
        _cpSearchCts?.Dispose();
        var cts = new CancellationTokenSource();
        _cpSearchCts = cts;

        var q = CpSearch.Trim();
        var rows = new List<TrackRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var sel in _cpSelected.Values.Where(IsCpCompatible))
        {
            var k = sel.Id > 0 ? $"local:{sel.Id}" : sel.Path;
            if (seen.Add(k)) rows.Add(sel);
        }

        // En Local y All no mostramos canciones hasta escribir al menos una letra en el buscador
        if (q.Length > 0 && CpTarget is PlaylistTarget.Local or PlaylistTarget.All)
        {
            foreach (var t in _cpLocalCache.Where(t =>
                         t.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                         (t.Artist?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false) ||
                         (t.Album?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)).Take(80))
            {
                var k = $"local:{t.Id}";
                if (seen.Add(k)) rows.Add(t);
            }
        }

        if (remote && q.Length > 0 && CpTarget != PlaylistTarget.Local)
        {
            var src = CpTarget switch
            {
                PlaylistTarget.Spotify => SearchSource.Spotify,
                PlaylistTarget.Tidal => SearchSource.Tidal,
                PlaylistTarget.YouTube => SearchSource.YouTube,
                _ => SearchSource.All,
            };
            CpStatus = Loc.T("Buscando canciones…");
            try
            {
                var res = await Online.SearchAsync(src, q, SearchFilter.Tracks, cts.Token);
                if (cts.Token.IsCancellationRequested) return;
                foreach (var rt in res.Tracks)
                {
                    var reg = Online.Register(rt);
                    if (IsCpCompatible(reg) && seen.Add(reg.Path)) rows.Add(reg);
                }
                CpStatus = rows.Count == 0 ? Loc.T("Sin resultados en línea.") : "";
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { CpStatus = ErrorLocalizer.Format(ex.Message); }
        }
        else if (q.Length == 0 && rows.Count == 0)
        {
            CpStatus = "";
        }

        CpTracks.Clear();
        foreach (var r in rows)
        {
            var k = r.Id > 0 ? $"local:{r.Id}" : r.Path;
            CpTracks.Add(new PickableTrackItem(r, _cpSelected.ContainsKey(k)));
        }
        OnPropertyChanged(nameof(CpCountText));
    }

    [RelayCommand]
    private async Task SubmitCreatePlaylistAsync()
    {
        if (CreatingPlaylist) return;
        var name = CpName.Trim();
        if (string.IsNullOrEmpty(name))
        {
            CpStatus = Loc.T("Escribí un nombre para la lista.");
            FocusCreatePlaylistRequested?.Invoke();
            return;
        }
        CreatingPlaylist = true;
        CpStatus = Loc.T("Creando lista…");
        try
        {
            var chosen = _cpSelected.Values.Where(IsCpCompatible).ToList();
            var err = await CreatePlaylistWithTracksAsync(name, CpTarget, chosen);
            if (err is not null)
            {
                CpStatus = err;
                return;
            }
            ShowCreatePlaylist = false;
        }
        finally
        {
            CreatingPlaylist = false;
        }
    }
    public bool ShowLibrary => !ShowSound && !ShowVisualizer && !ShowLyrics && !ShowAppearance && !ShowAccounts && !ShowHome && !ShowMenu;
    partial void OnShowHomeChanged(bool value) { OnPropertyChanged(nameof(ShowLibrary)); OnPropertyChanged(nameof(ShowLibrarySourceBadge)); OnPropertyChanged(nameof(CanNavigateBack)); }
    partial void OnShowMenuChanged(bool value) { OnPropertyChanged(nameof(ShowLibrary)); OnPropertyChanged(nameof(ShowLibrarySourceBadge)); OnPropertyChanged(nameof(CanNavigateBack)); }
    partial void OnShowAppearanceChanged(bool value) { OnPropertyChanged(nameof(ShowLibrary)); OnPropertyChanged(nameof(CanNavigateBack)); }
    partial void OnShowAccountsChanged(bool value) { OnPropertyChanged(nameof(ShowLibrary)); OnPropertyChanged(nameof(CanNavigateBack)); }
    partial void OnShowSoundChanged(bool value) { OnPropertyChanged(nameof(ShowLibrary)); OnPropertyChanged(nameof(CanNavigateBack)); }
    partial void OnShowLyricsChanged(bool value) { OnPropertyChanged(nameof(ShowLibrary)); OnPropertyChanged(nameof(CanNavigateBack)); }
    partial void OnShowVisualizerChanged(bool value) { OnPropertyChanged(nameof(ShowLibrary)); OnPropertyChanged(nameof(CanNavigateBack)); Visual.Run(value); }
    public LyricsViewModel Lyrics { get; }
    public SoundViewModel Sound { get; }
    public AppearanceViewModel Appearance { get; }
    /// <summary>Cuentas de Spotify y TIDAL (credenciales, sesión y listas).</summary>
    public AccountsViewModel Accounts { get; }
    public VisualizerViewModel Visual { get; }

    private TrackRow? _nowTrack;
    [ObservableProperty] private string _nowTitle = Loc.T("Nada en reproducción");
    [ObservableProperty] private string _nowArtist = "";
    [ObservableProperty] private string _nowAlbum = "";
    [ObservableProperty] private string _nowFormat = "";
    [ObservableProperty] private string _nowQualityTip = "";
    [ObservableProperty] private bool _isWasapiExclusive;
    public bool HasNowArtist => !string.IsNullOrWhiteSpace(NowArtist);
    public bool HasNowAlbum => !string.IsNullOrWhiteSpace(NowAlbum);
    public bool HasNowArtistAndAlbum => HasNowArtist && HasNowAlbum;
    public bool HasNowQuality => !string.IsNullOrWhiteSpace(NowFormat);
    public string WindowTitle => _nowTrack is null ? "PowerBay" : HasNowArtist ? $"PowerBay · {NowArtist} — {NowTitle}" : $"PowerBay · {NowTitle}";
    partial void OnNowTitleChanged(string value) => OnPropertyChanged(nameof(WindowTitle));
    public string NowArtistTip => HasNowArtist ? Loc.F("Ver artista en Biblioteca: {0}", NowArtist) : "";
    public string NowAlbumTip => HasNowAlbum ? Loc.F("Ver álbum en Biblioteca: {0}", NowAlbum) : "";
    public Avalonia.Media.IBrush QualityDotBrush => Avalonia.Media.SolidColorBrush.Parse(IsWasapiExclusive ? "#3DDC84" : "#6EB5D8");
    partial void OnNowArtistChanged(string value)
    {
        OnPropertyChanged(nameof(HasNowArtist));
        OnPropertyChanged(nameof(HasNowArtistAndAlbum));
        OnPropertyChanged(nameof(NowArtistTip));
    }
    partial void OnNowAlbumChanged(string value)
    {
        OnPropertyChanged(nameof(HasNowAlbum));
        OnPropertyChanged(nameof(HasNowArtistAndAlbum));
        OnPropertyChanged(nameof(NowAlbumTip));
    }
    partial void OnNowFormatChanged(string value) => OnPropertyChanged(nameof(HasNowQuality));
    partial void OnIsWasapiExclusiveChanged(bool value) => OnPropertyChanged(nameof(QualityDotBrush));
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
    public string DislikeGlyph => "";   // el estado activo lo marca el estilo .on
    partial void OnNowRatingChanged(int value) { foreach (var n in new[] { nameof(Liked), nameof(Disliked), nameof(LikeGlyph), nameof(DislikeGlyph) }) OnPropertyChanged(n); }
    private void Rate(int v)
    {
        if (_nowId > 0)
        {
            var nv = NowRating == v ? 0 : v;
            _repo.SetRating(_nowId, nv); _rated[_nowId] = nv; NowRating = nv;
            var isFav = nv >= 4;
            SyncVisibleTrackFavorite(_nowId.ToString(), "local", isFav);
            ShowToast(nv >= 4 ? Loc.T("Guardado en Me gusta") : nv > 0 ? Loc.T("Marcado como No me gusta") : Loc.T("Valoración quitada"));
            return;
        }
        if (v >= 4 && _pc?.Current is { } cur && RemoteTrack.ParseUri(cur.Path) is var (svc, id))
        {
            ToggleTrackFavoriteRow(cur);
            ShowToast(Liked ? Loc.T("Guardado en Me gusta") : Loc.T("Quitado de Me gusta"));
        }
    }
    [RelayCommand] private void Like() => Rate(5);
    [RelayCommand] private void Dislike() => Rate(1);

    [RelayCommand]
    private void OpenNowArtist()
    {
        if (_nowTrack is null || !HasNowArtist) return;
        if (_nowTrack.Id > 0)
        {
            var match = _repo.Artists().FirstOrDefault(a => string.Equals(a.Name, NowArtist, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                NavigateToLocalGroup(Section.Artists, FavoriteKind.Artist, match, new TrackFilter(ArtistId: match.Id));
                return;
            }
            OpenLibrarySearch(NowArtist, SearchSource.Local, SearchFilter.Artists);
            return;
        }
        var src = RemoteSearchSourceOf(_nowTrack.Path);
        OpenLibrarySearch(NowArtist, src, src == SearchSource.YouTube ? SearchFilter.Tracks : SearchFilter.Artists);
    }

    [RelayCommand]
    private void OpenNowAlbum()
    {
        if (_nowTrack is null || !HasNowAlbum) return;
        if (_nowTrack.Id > 0)
        {
            var albums = _repo.Albums();
            var match = (_nowTrack.AlbumId is { } aid ? albums.FirstOrDefault(a => a.Id == aid) : null)
                        ?? albums.FirstOrDefault(a => string.Equals(a.Name, NowAlbum, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                NavigateToLocalGroup(Section.Albums, FavoriteKind.Album, match, new TrackFilter(AlbumId: match.Id));
                return;
            }
            if (_nowTrack.AlbumId is { } fallbackId)
            {
                NavigateToLocalGroup(Section.Albums, FavoriteKind.Album, new GroupRow(fallbackId, NowAlbum, 0, NowArtist), new TrackFilter(AlbumId: fallbackId));
                return;
            }
            OpenLibrarySearch(NowAlbum, SearchSource.Local, SearchFilter.Albums);
            return;
        }
        var src = RemoteSearchSourceOf(_nowTrack.Path);
        OpenLibrarySearch(NowAlbum, src, src == SearchSource.YouTube ? SearchFilter.Tracks : SearchFilter.Albums);
    }

    private SearchSource RemoteSearchSourceOf(string path) => RemoteTrack.ParseUri(path)?.Service switch
    {
        "spotify" => SearchSource.Spotify,
        "tidal" => SearchSource.Tidal,
        "yt" => SearchSource.YouTube,
        _ => SearchSource.All,
    };

    private void NavigateToLocalGroup(Section section, FavoriteKind favKind, GroupRow row, TrackFilter filter)
    {
        PushHistory(new(NavViewKind.Section, section, SelectedHomeSource));
        InSearchMode = false;
        ShowFavoriteTabs = false;
        ShowHome = ShowMenu = ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = false;
        ShowPlaylistTools = false;
        _openPlaylist = null;
        _searchGroupKind = null;
        Tab = 0;
        var cat = Categories.First(c => c.Nav.Section == section);
        HeaderGlyph = cat.Glyph;
        HeaderColor = cat.Color;
        HeaderLogo = null;
        Header = row.Name;
        SetPlaylistFavoriteCtx(new FavoriteItemEntry(favKind, "local", row.Id.ToString(), row.Name, row.Count, row.Extra));
        ShowTracksPaged(_repo.Tracks(filter));
        _groupSection = section;
        CanGoBack = false;
    }

    private void OpenLibrarySearch(string query, SearchSource source, SearchFilter filter)
    {
        _suppressSourceReset = true;
        SelectedSource = SearchSources.First(x => x.Source == source);
        _suppressSourceReset = false;
        SelectedFilter = filter;
        SearchText = query;
        GoSearch();
    }

    // ---- temporizador de sueño ----
    private DateTime? _sleepAt;
    private bool _sleepAtEnd;
    private double _fadeBase = -1, _lastPos, _lastDur;
    [ObservableProperty] private string _sleepText = "";
    public bool SleepActive => _sleepAt is not null || _sleepAtEnd;
    /// <summary>minutos &gt; 0: dentro de ese plazo; 0: al terminar la pista actual; &lt; 0: desactivar.</summary>
    public void SetSleep(int minutes, bool notify = true)
    {
        RestoreFade();
        _sleepAt = minutes > 0 ? DateTime.UtcNow.AddMinutes(minutes) : null;
        _sleepAtEnd = minutes == 0;
        SleepText = minutes == 0 ? "fin" : "";
        OnPropertyChanged(nameof(SleepActive));
        if (!notify) return;
        ShowToast(minutes > 0
            ? Loc.F("Temporizador de sueño: {0} minutos", minutes)
            : minutes == 0 ? Loc.T("Pausa al terminar esta pista") : Loc.T("Temporizador de sueño desactivado"));
    }
    private void RestoreFade() { if (_fadeBase >= 0 && _player is not null) _player.Volume = (float)Volume; _fadeBase = -1; }
    private void SleepTick()
    {
        if (_sleepAt is { } at)
        {
            var left = at - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) { Pause(); SetSleep(-1, notify: false); return; }
            SleepText = TrackItem.Fmt(left);
            if (left < TimeSpan.FromSeconds(10) && _player is not null)   // baja el volumen en los últimos 10 s
            {
                _fadeBase = Volume;
                _player.Volume = (float)(Volume * left.TotalSeconds / 10);
            }
        }
        else if (_sleepAtEnd && _pc?.IsPlaying == true && DurationMs - PositionMs < 300) { Pause(); SetSleep(-1, notify: false); }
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
    [ObservableProperty] private bool _isMuted;
    private double _preMuteVolume = 0.8;
    private bool _suppressMuteSync;

    public string PlayGlyph => IsPlaying ? "" : "";
    public string PlayPauseTip => IsPlaying ? Loc.T("Pausar") : Loc.T("Reproducir");
    public string RepeatGlyph => Repeat == RepeatMode.One ? "" : "";
    public bool RepeatOn => Repeat != RepeatMode.Off;
    public bool RepeatIsOne => Repeat == RepeatMode.One;
    public string RepeatTip => Repeat switch
    {
        RepeatMode.All => Loc.T("Repetir: toda la cola"),
        RepeatMode.One => Loc.T("Repetir: esta pista"),
        _ => Loc.T("Repetir: desactivado"),
    };
    public string ShuffleTip => Shuffle ? Loc.T("Aleatorio: activado") : Loc.T("Aleatorio: desactivado");
    public string VolumePercentText => $"{(int)Math.Round(Math.Clamp(Volume, 0, 1) * 100)}%";
    public string VolumeGlyph => (IsMuted || Volume <= 0.0001) ? "\uE74F"
        : Volume < 0.34 ? "\uE993"
        : Volume < 0.67 ? "\uE994"
        : "\uE995";
    public string MuteTip => (IsMuted || Volume <= 0.0001) ? Loc.T("Activar sonido") : Loc.T("Silenciar");
    public string VolumeA11yName => (IsMuted || Volume <= 0.0001)
        ? Loc.T("Volumen: silenciado")
        : Loc.F("Volumen: {0}%", (int)Math.Round(Math.Clamp(Volume, 0, 1) * 100));
    partial void OnShuffleChanged(bool value) => OnPropertyChanged(nameof(ShuffleTip));
    partial void OnRepeatChanged(RepeatMode value)
    {
        OnPropertyChanged(nameof(RepeatGlyph));
        OnPropertyChanged(nameof(RepeatOn));
        OnPropertyChanged(nameof(RepeatIsOne));
        OnPropertyChanged(nameof(RepeatTip));
    }
    partial void OnIsMutedChanged(bool value)
    {
        OnPropertyChanged(nameof(VolumeGlyph));
        OnPropertyChanged(nameof(MuteTip));
        OnPropertyChanged(nameof(VolumeA11yName));
    }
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
        _selectedPlaylistTarget = PlaylistTargets[0];
        Accounts = new AccountsViewModel(_settings);
        Accounts.Spotify.PropertyChanged += (_, _) => OnPropertyChanged(nameof(ShowHomeConnectShortcut));
        Accounts.Tidal.PropertyChanged += (_, _) => OnPropertyChanged(nameof(ShowHomeConnectShortcut));
        Accounts.YouTube.PropertyChanged += (_, _) => OnPropertyChanged(nameof(ShowHomeConnectShortcut));
        Online = new OnlineService(() => _settings.Get("ytdlp.path"), Accounts);
        Online.StatusNotice += msg => ShowToast(msg, ToastKind.Warning);
        CoverCache.RemoteCover = Online.CoverAsync;
        CoverCache.RemoteCoverUrl = Online.CoverUrlAsync;
        _favorites.AddRange(HomePersistence.LoadFavorites(_settings));
        foreach (var kv in HomePersistence.LoadQuickAccess(_settings))
            _quickAccess[kv.Key] = kv.Value;
        RefreshHomeView();
        _playlists = new PlaylistStore(db, _repo);
        var lrcHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        Lyrics = new LyricsViewModel(_playlists, new LyricsResolver(new LrcLibClient(lrcHttp), Accounts.ServiceOf, PowerBay.Library.Lyrics.LoadRaw, Path.Combine(dir, "lyrics")));
        Volume = double.TryParse(Environment.GetEnvironmentVariable("POWERBAY_VOLUME"), System.Globalization.CultureInfo.InvariantCulture, out var v0)
            ? v0 : _settings.GetDouble("volume", 0.8);
        _preMuteVolume = Volume > 0.01 ? Volume : 0.8;
        IsMuted = Volume <= 0.0001;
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
            _pc.TrackFailed += (t, m) => ShowToast(Loc.F("No se pudo abrir «{0}»: {1}", t.Title, ErrorLocalizer.Format(m)), ToastKind.Error);
        }
        catch (Exception ex) { ShowToast(Loc.T("Sin salida de audio: ") + ErrorLocalizer.Format(ex.Message), ToastKind.Error); }

        Visual = new VisualizerViewModel(_player);
        Appearance = new AppearanceViewModel(_settings);
        Sound = new SoundViewModel(_player, _player, _settings, new EqPresetStore(db));
        Sound.PullVolume(Volume); Sound.VolumeSink = v => Volume = v;
        Sound.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(SoundViewModel.EqEnabled) or nameof(SoundViewModel.ToneEnabled) or nameof(SoundViewModel.RevEnabled)
                or nameof(SoundViewModel.Mono) or nameof(SoundViewModel.Balance) or nameof(SoundViewModel.Expand)
                or nameof(SoundViewModel.TempoPct) or nameof(SoundViewModel.RgMode) or nameof(SoundViewModel.Exclusive)
                or nameof(SoundViewModel.OutputInfo))
                UpdateNowFormat(_nowTrack);
        };
        RestoreQueue();
        _timer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Normal, (_, _) => OnTick());
        _timer.Start();
        SelectedNav = Nav[0];
        _navInitialized = true;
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
        PushHistory(new(NavViewKind.Home, HomeSource: SelectedHomeSource));
        InSearchMode = false;
        ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = ShowMenu = false;
        ShowHome = true; Tab = 0; Header = Loc.T("Biblioteca"); HeaderLogo = null; CanGoBack = false; HeaderGlyph = ""; HeaderColor = "#4A90D9";
        SetPlaylistFavoriteCtx(null);
        RefreshHomeView();
    }

    [RelayCommand]
    private void SetHomeSource(string name)
    {
        SelectedHomeSource = name switch
        {
            "Local" => HomeSource.Local,
            "Spotify" => HomeSource.Spotify,
            "Tidal" => HomeSource.Tidal,
            "YouTube" => HomeSource.YouTube,
            _ => HomeSource.All,
        };
    }

    [RelayCommand]
    private void OpenHomeConnect()
    {
        var n = N(Section.Accounts);
        if (SelectedNav == n) LoadSection(n.Section); else SelectedNav = n;
    }

    [RelayCommand]
    private void SearchInYouTubeHome()
    {
        _suppressSourceReset = true;
        SelectedSource = SearchSources.First(x => x.Source == SearchSource.YouTube);
        _suppressSourceReset = false;
        SelectedFilter = SearchFilter.Tracks;
        GoSearch();
    }

    private void RefreshHomeView()
    {
        FilteredCategories.Clear();
        IEnumerable<Section> visibleSections = SelectedHomeSource switch
        {
            HomeSource.Spotify or HomeSource.Tidal =>
                [Section.FavoritePlaylists, Section.Songs, Section.Albums, Section.Artists, Section.Playlists],
            HomeSource.YouTube => [Section.FavoritePlaylists, Section.Songs, Section.Playlists],
            _ =>
            [
                Section.FavoritePlaylists, Section.Songs, Section.Albums, Section.Artists,
                Section.Playlists, Section.Folders, Section.Genres, Section.Years,
                Section.Composers, Section.MostPlayed, Section.TopRated,
            ],
        };
        foreach (var sec in visibleSections)
            FilteredCategories.Add(Categories.First(c => c.Nav.Section == sec));

        QuickAccessItems.Clear();
        foreach (var snap in _quickAccess.Values
                     .Where(q => SourceBadgeHelper.Matches(q.Source, SelectedHomeSource))
                     .OrderByDescending(q => q.UpdatedAt))
        {
            QuickAccessItems.Add(new QuickAccessItem(snap));
        }
        OnPropertyChanged(nameof(HasQuickAccess));
        OnPropertyChanged(nameof(HasFilteredCategories));
    }

    [RelayCommand]
    private void OpenQuickAccess(QuickAccessItem? item)
    {
        if (item is null) return;
        var snap = item.Snapshot;
        if (snap.Kind == QuickAccessKind.YouTubeTrack && snap.Track is { } rt && _pc is not null)
        {
            var row = Online.Register(rt);
            _pc.Play([row], 0, false);
            RefreshQueue();
            return;
        }
        if (snap.Kind == QuickAccessKind.LocalFolder && snap.FolderId is { } fid && _repo.Folder(fid) is { } folder)
        {
            PushHistory(new(NavViewKind.Section, Section.Folders, SelectedHomeSource));
            InSearchMode = false;
            ShowHome = ShowMenu = ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = false;
            Tab = 0;
            var cat = Categories.First(c => c.Nav.Section == Section.Folders);
            HeaderGlyph = cat.Glyph; HeaderColor = cat.Color; HeaderLogo = null;
            Header = folder.Name;
            ShowPlaylistTools = false;
            SetPlaylistFavoriteCtx(null);
            _groupSection = Section.Folders;
            ShowTracksPaged(_repo.Tracks(new TrackFilter(FolderId: fid)));
            _groupSection = Section.Folders;
            CanGoBack = false;
            return;
        }
        if (snap.Kind == QuickAccessKind.Playlist)
        {
            _ = OpenRemotePlaylistByIdAsync(snap.Source, snap.TargetId, snap.Title, snap.CoverUrl);
        }
    }

    [RelayCommand]
    private void GoMenu()
    {
        PushHistory(new(NavViewKind.Menu));
        InSearchMode = false;
        ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = ShowHome = false;
        ShowMenu = true; Tab = 3; Header = Loc.T("Menú"); HeaderLogo = null; CanGoBack = false; HeaderGlyph = ""; HeaderColor = "#4EA8DE";
    }

    /// <summary>Pestaña unificada de búsqueda: siempre permanece en una sola vista con selector de fuente.</summary>
    public event Action? FocusSearchRequested;
    [RelayCommand]
    private void GoSearch()
    {
        PushHistory(new(NavViewKind.Search, SearchText: SearchText));
        InSearchMode = true;
        ShowHome = ShowMenu = ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = false;
        Tab = 2; CanGoBack = false; ShowPlaylistTools = false;
        SetPlaylistFavoriteCtx(null);
        HeaderLogo = null; HeaderGlyph = "\uE721"; HeaderColor = "#4A90D9";
        OnPropertyChanged(nameof(ShowSearchFilters));
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            _ = RunSearchAsync(immediate: true);
        }
        else
        {
            Header = Loc.T("Buscar");
            Tracks.Clear(); Groups.Clear(); ShowGroups = false;
            ResetPagination();
            IsEmpty = true; Status = "";
            OnPropertyChanged(nameof(EmptyText));
        }
        FocusSearchRequested?.Invoke();
    }

    /// <summary>Salta ±segundos (los botones pequeños del transporte).</summary>
    [RelayCommand] private void SeekBy(string seconds) => SeekTo(Math.Clamp(PositionMs + double.Parse(seconds, System.Globalization.CultureInfo.InvariantCulture) * 1000, 0, DurationMs));

    partial void OnSelectedNavChanged(NavItem? value)
    {
        if (value is null) return;
        InSearchMode = false;
        if (value.Section is not (Section.Spotify or Section.Tidal))
        {
            _suppressSourceReset = true;
            SelectedSource = SearchSourceForHome(SelectedHomeSource);
            _suppressSourceReset = false;
        }
        SearchText = "";
        LoadSection(value.Section);
    }

    private SearchSourceOption SearchSourceForHome(HomeSource home) => home switch
    {
        HomeSource.Local => SearchSources.First(x => x.Source == SearchSource.Local),
        HomeSource.Spotify => SearchSources.First(x => x.Source == SearchSource.Spotify),
        HomeSource.Tidal => SearchSources.First(x => x.Source == SearchSource.Tidal),
        HomeSource.YouTube => SearchSources.First(x => x.Source == SearchSource.YouTube),
        _ => SearchSources.First(x => x.Source == SearchSource.All),
    };

    private void LoadSection(Section s)
    {
        var effectiveSection = s is Section.Spotify or Section.Tidal ? Section.Playlists : s;
        PushHistory(new(NavViewKind.Section, effectiveSection, SelectedHomeSource));
        InSearchMode = false;
        ShowHome = false; ShowMenu = false;
        ShowFavoriteTabs = s == Section.FavoritePlaylists;
        _searchGroupKind = null;
        SetPlaylistFavoriteCtx(null);
        var cat = Categories.Concat(MenuItems).Concat(RemoteCategories).FirstOrDefault(c => c.Nav.Section == s);
        HeaderGlyph = cat?.Glyph ?? (s == Section.Sound ? "" : ""); HeaderColor = cat?.Color ?? (s == Section.Sound ? "#3DDC3D" : "#4A90D9");
        HeaderLogo = cat?.Logo is null ? null : cat;
        Tab = s switch { Section.Sound => 1, Section.Lyrics or Section.Visualizer or Section.Appearance or Section.Accounts => 3, _ => 0 };
        ShowAppearance = s == Section.Appearance;
        ShowAccounts = s == Section.Accounts;
        ShowSound = s == Section.Sound;
        ShowVisualizer = s == Section.Visualizer;
        ShowLyrics = s == Section.Lyrics;
        _openPlaylist = null;
        ShowPlaylistTools = s == Section.Playlists;
        if (s == Section.Playlists)
        {
            var defaultTarget = SelectedHomeSource switch
            {
                HomeSource.Local => PlaylistTarget.Local,
                HomeSource.Spotify => PlaylistTarget.Spotify,
                HomeSource.Tidal => PlaylistTarget.Tidal,
                HomeSource.YouTube => PlaylistTarget.YouTube,
                _ => PlaylistTarget.All,
            };
            SelectedPlaylistTarget = PlaylistTargets.First(x => x.Target == defaultTarget);
        }
        Header = Nav.First(n => n.Section == s).Name;
        CanGoBack = false;
        ResetPagination();
        if (ShowSound || ShowVisualizer || ShowLyrics || ShowAppearance || ShowAccounts) return;
        if (s is Section.Spotify or Section.Tidal)
        {
            SelectedHomeSource = s == Section.Spotify ? HomeSource.Spotify : HomeSource.Tidal;
            LoadSection(Section.Playlists);
            return;
        }
        if (s == Section.MostPlayed) { _groupSection = null; OnPropertyChanged(nameof(ShowAddFolderInToolbar)); ShowTracksPaged(_repo.Tracks(new TrackFilter(Sort: TrackSort.MostPlayed, OnlyPlayed: true))); return; }
        if (s == Section.TopRated) { _groupSection = null; OnPropertyChanged(nameof(ShowAddFolderInToolbar)); ShowTracksPaged(_repo.Tracks(new TrackFilter(Sort: TrackSort.TopRated, OnlyRated: true)).Where(r => RatingOf(r) >= 4).ToList()); return; }
        if (s == Section.Songs) { _groupSection = null; OnPropertyChanged(nameof(ShowAddFolderInToolbar)); _ = LoadUnifiedSongsAsync(); return; }
        if (s == Section.Albums) { _groupSection = s; OnPropertyChanged(nameof(ShowAddFolderInToolbar)); _ = LoadUnifiedAlbumsAsync(); return; }
        if (s == Section.Artists) { _groupSection = s; OnPropertyChanged(nameof(ShowAddFolderInToolbar)); _ = LoadUnifiedArtistsAsync(); return; }
        if (s == Section.Playlists) { _groupSection = s; OnPropertyChanged(nameof(ShowAddFolderInToolbar)); _ = LoadUnifiedPlaylistsAsync(); return; }
        if (s == Section.FavoritePlaylists) { _groupSection = s; OnPropertyChanged(nameof(ShowAddFolderInToolbar)); LoadFavoritesHub(); return; }

        _groupSection = s;
        OnPropertyChanged(nameof(ShowAddFolderInToolbar));
        IReadOnlyList<GroupRow> g = s switch
        {
            Section.Genres => _repo.Genres(),
            Section.Years => _repo.Years(), Section.Composers => _repo.Composers(),
            _ => _repo.FoldersFlat(),
        };
        Groups.Clear();
        foreach (var r in g) Groups.Add(new GroupListItem(r));
        ShowGroups = true; IsEmpty = Groups.Count == 0; OnPropertyChanged(nameof(EmptyText));
    }

    // ---- Favoritos unificados (Listas, Álbumes, Artistas y Canciones) ----
    private bool IsFavorite(FavoriteKind kind, string service, string id) =>
        _favorites.Any(f => f.Kind == kind && string.Equals(f.Service, service, StringComparison.OrdinalIgnoreCase) && string.Equals(f.Id, id, StringComparison.Ordinal));

    private bool IsTrackFavorite(TrackRow r)
    {
        if (r.Id > 0) return RatingOf(r) >= 4 || IsFavorite(FavoriteKind.Track, "local", r.Id.ToString());
        return RemoteTrack.ParseUri(r.Path) is var (svc, id) && IsFavorite(FavoriteKind.Track, svc, id);
    }

    private void SetPlaylistFavoriteCtx(FavoriteItemEntry? ctx)
    {
        _currentFavoriteCtx = ctx;
        OnPropertyChanged(nameof(CurrentPlaylistCanFavorite));
        OnPropertyChanged(nameof(IsCurrentPlaylistFavorite));
        OnPropertyChanged(nameof(CurrentPlaylistFavGlyph));
        OnPropertyChanged(nameof(CurrentPlaylistFavBrush));
        OnPropertyChanged(nameof(CurrentPlaylistFavTip));
    }

    private void ToggleFavoriteEntry(FavoriteItemEntry entry)
    {
        var idx = _favorites.FindIndex(f => f.Key.Equals(entry.Key, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) _favorites.RemoveAt(idx);
        else _favorites.Insert(0, entry);
        HomePersistence.SaveFavorites(_settings, _favorites);
        OnPropertyChanged(nameof(IsCurrentPlaylistFavorite));
        OnPropertyChanged(nameof(CurrentPlaylistFavGlyph));
        OnPropertyChanged(nameof(CurrentPlaylistFavBrush));
        OnPropertyChanged(nameof(CurrentPlaylistFavTip));
    }

    private void SyncVisibleTrackFavorite(string id, string service, bool isFav)
    {
        foreach (var ti in Tracks)
        {
            var match = service == "local"
                ? ti.Row.Id > 0 && ti.Row.Id.ToString() == id
                : RemoteTrack.ParseUri(ti.Row.Path) is var (s, tid) && s == service && tid == id;
            if (match) ti.IsFavorite = isFav;
        }
    }

    private void ToggleTrackFavoriteRow(TrackRow row)
    {
        if (row.Id > 0)
        {
            var nowFav = !IsTrackFavorite(row);
            var rating = nowFav ? 5 : 0;
            _repo.SetRating(row.Id, rating);
            _rated[row.Id] = rating;
            if (_nowId == row.Id) NowRating = rating;
            var key = FavoriteItemEntry.KeyOf(FavoriteKind.Track, "local", row.Id.ToString());
            _favorites.RemoveAll(f => f.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
            if (nowFav)
                _favorites.Insert(0, new FavoriteItemEntry(FavoriteKind.Track, "local", row.Id.ToString(), row.Title, 0, row.Artist));
            HomePersistence.SaveFavorites(_settings, _favorites);
            SyncVisibleTrackFavorite(row.Id.ToString(), "local", nowFav);
        }
        else if (RemoteTrack.ParseUri(row.Path) is var (svc, id))
        {
            var rt = Online.LookupTrack(row.Path) ?? new RemoteTrack(svc, id, row.Title, row.Artist ?? "", row.Album, row.DurationMs, null, null);
            var entry = new FavoriteItemEntry(FavoriteKind.Track, svc, id, rt.Title, 0, rt.Artist, rt.CoverUrl, rt);
            ToggleFavoriteEntry(entry);
            var nowFav = IsFavorite(FavoriteKind.Track, svc, id);
            SyncVisibleTrackFavorite(id, svc, nowFav);
            if (_pc?.Current is { } cur && cur.Path == row.Path) NowRating = nowFav ? 5 : 0;
        }
        if (_groupSection == Section.FavoritePlaylists && ShowFavoriteTabs && SelectedFavoriteTab == FavoriteKind.Track)
            LoadFavoritesHub();
    }

    [RelayCommand]
    private void ToggleTrackFavorite(TrackItem? item)
    {
        if (item is null) return;
        ToggleTrackFavoriteRow(item.Row);
    }

    [RelayCommand]
    private void ToggleGroupFavorite(GroupListItem? item)
    {
        if (item is null || item.ToFavoriteEntry() is not { } entry) return;
        ToggleFavoriteEntry(entry);
        item.IsFavorite = IsFavorite(entry.Kind, entry.Service, entry.Id);
        if (_groupSection == Section.FavoritePlaylists && ShowGroups)
            LoadFavoritesHub();
    }

    [RelayCommand]
    private void ToggleCurrentPlaylistFavorite()
    {
        if (_currentFavoriteCtx is not { } entry) return;
        ToggleFavoriteEntry(entry);
    }

    [RelayCommand]
    private void SetFavoriteTab(string name)
    {
        SelectedFavoriteTab = name switch
        {
            "Albums" => FavoriteKind.Album,
            "Artists" => FavoriteKind.Artist,
            "Tracks" => FavoriteKind.Track,
            _ => FavoriteKind.Playlist,
        };
        LoadFavoritesHub();
    }

    private void LoadFavoritesHub()
    {
        ShowFavoriteTabs = true;
        CanGoBack = false;
        SetPlaylistFavoriteCtx(null);
        Status = "";
        var showBadge = SelectedHomeSource == HomeSource.All;

        if (SelectedFavoriteTab == FavoriteKind.Track)
        {
            var rows = new List<TrackRow>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (SelectedHomeSource is HomeSource.All or HomeSource.Local)
            {
                foreach (var r in _repo.Tracks(new TrackFilter(Sort: TrackSort.TopRated, OnlyRated: true)).Where(x => RatingOf(x) >= 4))
                {
                    if (seen.Add($"local:{r.Id}")) rows.Add(r);
                }
            }
            foreach (var f in _favorites.Where(f => f.Kind == FavoriteKind.Track && SourceBadgeHelper.Matches(f.Service, SelectedHomeSource)))
            {
                if (f.Service == "local" && long.TryParse(f.Id, out var lid))
                {
                    if (seen.Add($"local:{lid}") && _repo.Track(lid) is { } lt) rows.Add(lt);
                }
                else if (f.Track is { } rt && seen.Add($"{rt.Service}:{rt.Id}"))
                {
                    rows.Add(Online.Register(rt));
                }
            }
            ShowTracksPaged(rows);
            return;
        }

        Groups.Clear();
        foreach (var f in _favorites.Where(f => f.Kind == SelectedFavoriteTab && SourceBadgeHelper.Matches(f.Service, SelectedHomeSource)))
        {
            var id = long.TryParse(f.Id, out var lid) && f.Service == "local" ? lid : 0;
            RemoteAlbum? rAlb = f.Kind == FavoriteKind.Album && f.Service != "local" ? new RemoteAlbum(f.Service, f.Id, f.Name, f.Extra ?? "", null, f.Count, f.CoverUrl) : null;
            RemoteArtist? rArt = f.Kind == FavoriteKind.Artist && f.Service != "local" ? new RemoteArtist(f.Service, f.Id, f.Name, f.CoverUrl) : null;
            RemotePlaylist? rPl = f.Kind == FavoriteKind.Playlist && f.Service != "local" ? new RemotePlaylist(f.Service, f.Id, f.Name, f.Extra, f.Count, f.CoverUrl) : null;
            Groups.Add(new GroupListItem(
                new GroupRow(id, f.Name, f.Count, f.Extra),
                sourceId: f.Service,
                showSourceBadge: showBadge,
                favoriteKind: f.Kind,
                isFavorite: true,
                itemId: f.Id,
                coverUrl: f.CoverUrl,
                remoteAlbum: rAlb,
                remoteArtist: rArt,
                remotePlaylist: rPl));
        }
        ResetPagination();
        ShowGroups = true;
        IsEmpty = Groups.Count == 0;
        OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>"Ver mis listas" de una cuenta conectada, desde Cuentas.</summary>
    [RelayCommand]
    private void OpenAccountLists(AccountViewModel a)
    {
        SelectedHomeSource = a switch
        {
            TidalAccount => HomeSource.Tidal,
            YouTubeAccount => HomeSource.YouTube,
            _ => HomeSource.Spotify,
        };
        LoadSection(Section.Playlists);
    }

    private async Task LoadUnifiedSongsAsync()
    {
        var home = SelectedHomeSource;
        if (home == HomeSource.Spotify)
        {
            await OpenRemotePlaylistByIdAsync("spotify", "liked", Loc.T("Tus Me Gusta"));
            CanGoBack = false;
            return;
        }
        if (home == HomeSource.Tidal)
        {
            await OpenRemotePlaylistByIdAsync("tidal", "liked", Loc.T("Tus Me Gusta"));
            CanGoBack = false;
            return;
        }
        if (home == HomeSource.YouTube)
        {
            if (Accounts.YouTube.Connected)
            {
                await OpenRemotePlaylistByIdAsync("yt", "LM", Loc.T("Música que te gusta"));
                CanGoBack = false;
                return;
            }
            var ytFavs = _favorites
                .Where(f => f.Kind == FavoriteKind.Track && f.Service == "yt" && f.Track is not null)
                .Select(f => Online.Register(f.Track!))
                .ToList();
            ShowTracksPaged(ytFavs);
            return;
        }

        var localRows = _repo.Tracks(new TrackFilter(Sort: TrackSort.Title)).ToList();
        if (home == HomeSource.Local)
        {
            ShowTracksPaged(localRows);
            return;
        }

        // HomeSource.All: combina canciones locales + canciones con like de Spotify/TIDAL/YouTube
        var merged = new List<TrackRow>(localRows);
        var seen = new HashSet<string>(merged.Select(r => $"local:{r.Id}"), StringComparer.OrdinalIgnoreCase);
        foreach (var f in _favorites.Where(f => f.Kind == FavoriteKind.Track && f.Service != "local" && f.Track is not null))
        {
            if (seen.Add($"{f.Service}:{f.Id}")) merged.Add(Online.Register(f.Track!));
        }

        var remoteSources = ConnectedServicesFor(home);
        if (remoteSources.Count > 0)
        {
            if (merged.Count == 0) Status = Loc.T("Cargando canciones guardadas…");
            var tasks = remoteSources.Select(async svc =>
            {
                try { return (await svc.ListTracksPageAsync("liked", 0, PageSize)).Tracks; }
                catch { return (IReadOnlyList<RemoteTrack>)[]; }
            });
            var remotePages = await Task.WhenAll(tasks);
            if (_groupSection is not null || SelectedHomeSource != home || InSearchMode || ShowHome) return;
            foreach (var list in remotePages)
                foreach (var t in list)
                    if (seen.Add($"{t.Service}:{t.Id}")) merged.Add(Online.Register(t));
            Status = "";
        }
        ShowTracksPaged(merged);
    }

    private List<IMusicService> ConnectedServicesFor(HomeSource home)
    {
        var list = new List<IMusicService>();
        if (home is HomeSource.All or HomeSource.Spotify && Accounts.Spotify.Connected) list.Add(Accounts.Spotify.Service);
        if (home is HomeSource.All or HomeSource.Tidal && Accounts.Tidal.Connected) list.Add(Accounts.Tidal.Service);
        if (home is HomeSource.All or HomeSource.YouTube && Accounts.YouTube.Connected) list.Add(Accounts.YouTube.Service);
        return list;
    }

    private async Task LoadUnifiedAlbumsAsync()
    {
        Groups.Clear();
        ShowGroups = true;
        IsEmpty = false;
        var home = SelectedHomeSource;
        var showBadge = home == HomeSource.All;
        var items = new List<GroupListItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (home is HomeSource.All or HomeSource.Local)
        {
            foreach (var a in _repo.Albums())
            {
                var aid = a.Id.ToString();
                seen.Add($"local:{aid}");
                items.Add(new GroupListItem(a, "local", showBadge, FavoriteKind.Album, IsFavorite(FavoriteKind.Album, "local", aid), aid));
            }
        }

        foreach (var f in _favorites.Where(f => f.Kind == FavoriteKind.Album && f.Service != "local" && SourceBadgeHelper.Matches(f.Service, home)))
        {
            if (!seen.Add($"{f.Service}:{f.Id}")) continue;
            var rAlb = new RemoteAlbum(f.Service, f.Id, f.Name, f.Extra ?? "", null, f.Count, f.CoverUrl);
            items.Add(new GroupListItem(new GroupRow(0, f.Name, f.Count, f.Extra), f.Service, showBadge, FavoriteKind.Album, true, f.Id, f.CoverUrl, remoteAlbum: rAlb));
        }

        var remoteSources = ConnectedServicesFor(home);
        if (remoteSources.Count > 0)
        {
            Status = Loc.T("Cargando álbumes guardados…");
            var tasks = remoteSources.Select(async svc =>
            {
                try { return (svc, Albums: await svc.SavedAlbumsAsync()); }
                catch { return (svc, Albums: (IReadOnlyList<RemoteAlbum>)[]); }
            });
            var results = await Task.WhenAll(tasks);
            if (_groupSection != Section.Albums || SelectedHomeSource != home || InSearchMode || ShowHome) return;
            foreach (var res in results)
            {
                foreach (var a in res.Albums)
                {
                    if (!seen.Add($"{a.Service}:{a.Id}")) continue;
                    var extra = string.Join(" · ", new[] { a.Artist, a.Year?.ToString() }.Where(s => !string.IsNullOrEmpty(s)));
                    items.Add(new GroupListItem(new GroupRow(0, a.Title, a.TrackCount, extra), a.Service, showBadge, FavoriteKind.Album, true, a.Id, a.CoverUrl, remoteAlbum: a));
                }
            }
            Status = "";
        }
        else Status = "";

        Groups.Clear();
        foreach (var item in items.OrderByDescending(i => i.IsFavorite).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            Groups.Add(item);
        IsEmpty = Groups.Count == 0;
        OnPropertyChanged(nameof(EmptyText));
    }

    private async Task LoadUnifiedArtistsAsync()
    {
        Groups.Clear();
        ShowGroups = true;
        IsEmpty = false;
        var home = SelectedHomeSource;
        var showBadge = home == HomeSource.All;
        var items = new List<GroupListItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (home is HomeSource.All or HomeSource.Local)
        {
            foreach (var a in _repo.Artists())
            {
                var aid = a.Id.ToString();
                seen.Add($"local:{aid}");
                items.Add(new GroupListItem(a, "local", showBadge, FavoriteKind.Artist, IsFavorite(FavoriteKind.Artist, "local", aid), aid));
            }
        }

        foreach (var f in _favorites.Where(f => f.Kind == FavoriteKind.Artist && f.Service != "local" && SourceBadgeHelper.Matches(f.Service, home)))
        {
            if (!seen.Add($"{f.Service}:{f.Id}")) continue;
            var rArt = new RemoteArtist(f.Service, f.Id, f.Name, f.CoverUrl);
            items.Add(new GroupListItem(new GroupRow(0, f.Name, 0), f.Service, showBadge, FavoriteKind.Artist, true, f.Id, f.CoverUrl, remoteArtist: rArt));
        }

        var remoteSources = ConnectedServicesFor(home);
        if (remoteSources.Count > 0)
        {
            Status = Loc.T("Cargando artistas guardados…");
            var tasks = remoteSources.Select(async svc =>
            {
                try { return (svc, Artists: await svc.SavedArtistsAsync()); }
                catch { return (svc, Artists: (IReadOnlyList<RemoteArtist>)[]); }
            });
            var results = await Task.WhenAll(tasks);
            if (_groupSection != Section.Artists || SelectedHomeSource != home || InSearchMode || ShowHome) return;
            foreach (var res in results)
            {
                foreach (var a in res.Artists)
                {
                    if (!seen.Add($"{a.Service}:{a.Id}")) continue;
                    items.Add(new GroupListItem(new GroupRow(0, a.Name, 0), a.Service, showBadge, FavoriteKind.Artist, true, a.Id, a.CoverUrl, remoteArtist: a));
                }
            }
            Status = "";
        }
        else Status = "";

        Groups.Clear();
        foreach (var item in items.OrderByDescending(i => i.IsFavorite).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            Groups.Add(item);
        IsEmpty = Groups.Count == 0;
        OnPropertyChanged(nameof(EmptyText));
    }

    private async Task LoadUnifiedPlaylistsAsync()
    {
        Groups.Clear();
        ShowGroups = true;
        IsEmpty = false;
        var home = SelectedHomeSource;
        var includeLocal = home is HomeSource.All or HomeSource.Local;
        var includeUniversal = home == HomeSource.All;
        var includeYtLocal = home is HomeSource.All or HomeSource.YouTube;
        var items = new List<GroupListItem>();
        var showBadge = home == HomeSource.All;

        if (includeLocal || includeUniversal || includeYtLocal)
        {
            foreach (var p in _playlists.List())
            {
                var k = p.Kind.ToLowerInvariant();
                if (k == "universal" && !includeUniversal) continue;
                if (k == "local" && !includeLocal) continue;
                if (k == "yt" && !includeYtLocal) continue;
                var src = k is "universal" or "yt" ? k : "local";
                var pid = p.Id.ToString();
                items.Add(new GroupListItem(
                    new GroupRow(p.Id, p.Name, p.Count),
                    sourceId: src,
                    showSourceBadge: showBadge || k == "universal",
                    favoriteKind: FavoriteKind.Playlist,
                    isFavorite: IsFavorite(FavoriteKind.Playlist, src, pid),
                    itemId: pid));
            }
        }

        var remoteSources = ConnectedServicesFor(home);
        if (remoteSources.Count > 0)
        {
            if (home != HomeSource.All && !remoteSources[0].SignedIn)
            {
                SelectedNav = N(Section.Accounts);
                return;
            }
            Status = Loc.T("Cargando tus listas…");
            var tasks = remoteSources.Select(async svc =>
            {
                try { return (svc, Lists: await svc.ListsAsync(), Err: (string?)null); }
                catch (Exception ex) { return (svc, Lists: (IReadOnlyList<RemoteList>)[], Err: ex.Message); }
            });
            var results = await Task.WhenAll(tasks);
            if (_groupSection != Section.Playlists || SelectedHomeSource != home || InSearchMode || ShowHome) return;

            foreach (var res in results)
            {
                if (res.Err is null) _remotePlaylistsCache[res.svc.Id] = res.Lists;
                foreach (var l in res.Lists)
                {
                    items.Add(new GroupListItem(
                        new GroupRow(0, l.Name, l.Count),
                        sourceId: res.svc.Id,
                        showSourceBadge: showBadge,
                        favoriteKind: FavoriteKind.Playlist,
                        isFavorite: IsFavorite(FavoriteKind.Playlist, res.svc.Id, l.Id),
                        itemId: l.Id,
                        coverUrl: l.CoverUrl,
                        remoteList: l));
                }
            }
            var firstErr = results.FirstOrDefault(r => r.Err is not null).Err;
            Status = "";
            if (items.Count == 0 && firstErr is not null) ShowToast(firstErr, ToastKind.Error);
        }
        else
        {
            Status = "";
        }

        Groups.Clear();
        foreach (var item in items.OrderByDescending(i => i.IsFavorite))
            Groups.Add(item);
        IsEmpty = Groups.Count == 0;
        OnPropertyChanged(nameof(EmptyText));
    }

    private async Task OpenRemotePlaylistByIdAsync(string svcId, string listId, string title, string? coverUrl = null)
    {
        var svc = _accountsService(svcId);
        if (svc is null) return;
        if (!svc.SignedIn) { SelectedNav = N(Section.Accounts); return; }
        InSearchMode = false;
        ShowFavoriteTabs = false;
        ShowHome = ShowMenu = ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = false;
        Tab = 0;
        ShowPlaylistTools = false;
        _groupSection ??= Section.Playlists;
        var ctx = new FavoriteItemEntry(FavoriteKind.Playlist, svcId, listId, title, 0, SourceBadgeHelper.Label(svcId), coverUrl);
        await OpenPagedRemoteTracksAsync(
            title,
            offset => PaginateServiceAsync(async () =>
            {
                var p = await svc.ListTracksPageAsync(listId, offset, PageSize);
                return new TrackRowPage(p.Tracks.Select(Online.Register).ToList(), p.Total, p.Offset, p.Limit, p.HasMore);
            }),
            ctx);
    }

    private IMusicService? _accountsService(string svcId) => Accounts.ServiceOf(svcId);

    private static async Task<TrackRowPage> PaginateServiceAsync(Func<Task<TrackRowPage>> fn) => await fn();

    public void OpenGroup(GroupListItem g)
    {
        if (_searchGroupKind is { } kind) { _ = OpenSearchGroupAsync(kind, g); return; }
        ShowFavoriteTabs = false;
        if (g.FavoriteKind == FavoriteKind.Playlist)
        {
            if (g.SourceId is "local" or "universal" || (g.SourceId == "yt" && g.Row.Id > 0))
            {
                var pid = g.ItemId;
                var lid = long.TryParse(pid, out var parsed) ? parsed : g.Row.Id;
                _openPlaylist = lid;
                Header = g.Name;
                ShowPlaylistTools = false;
                SetPlaylistFavoriteCtx(new FavoriteItemEntry(FavoriteKind.Playlist, g.SourceId, pid, g.Name, g.Count));
                ShowTracksPaged(PlaylistTracksAsRows(lid));
                CanGoBack = true;
                return;
            }
            _ = OpenRemotePlaylistByIdAsync(g.SourceId, g.ItemId, g.Name, g.CoverUrl);
            return;
        }
        if (g.FavoriteKind == FavoriteKind.Album && g.SourceId != "local")
        {
            var alb = g.RemoteAlbum ?? new RemoteAlbum(g.SourceId, g.ItemId, g.Name, g.Extra ?? "", null, g.Count, g.CoverUrl);
            var ctx = new FavoriteItemEntry(FavoriteKind.Album, alb.Service, alb.Id, alb.Title, alb.TrackCount, g.Extra, alb.CoverUrl);
            _ = OpenPagedRemoteTracksAsync(alb.Title, offset => Online.AlbumTracksPageAsync(alb, offset, PageSize), ctx);
            return;
        }
        if (g.FavoriteKind == FavoriteKind.Artist && g.SourceId != "local")
        {
            var art = g.RemoteArtist ?? new RemoteArtist(g.SourceId, g.ItemId, g.Name, g.CoverUrl);
            var ctx = new FavoriteItemEntry(FavoriteKind.Artist, art.Service, art.Id, art.Name, 0, null, art.CoverUrl);
            _ = OpenPagedRemoteTracksAsync(art.Name, async offset =>
            {
                if (offset > 0) return new TrackRowPage([], 0, offset, PageSize, false);
                var list = await Online.ArtistTracksAsync(art);
                return new TrackRowPage(list, list.Count, 0, PageSize, false);
            }, ctx);
            return;
        }

        var f = g.FavoriteKind switch
        {
            FavoriteKind.Album => new TrackFilter(AlbumId: g.Row.Id),
            FavoriteKind.Artist => new TrackFilter(ArtistId: g.Row.Id),
            _ => _groupSection switch
            {
                Section.Albums => new TrackFilter(AlbumId: g.Row.Id), Section.Artists => new TrackFilter(ArtistId: g.Row.Id),
                Section.Genres => new TrackFilter(GenreId: g.Row.Id), Section.Years => new TrackFilter(Year: (int)g.Row.Id),
                Section.Composers => new TrackFilter(ComposerId: g.Row.Id), _ => new TrackFilter(FolderId: g.Row.Id),
            },
        };
        var back = _groupSection;
        Header = g.Name;
        SetPlaylistFavoriteCtx(g.ToFavoriteEntry());
        ShowTracksPaged(_repo.Tracks(f));
        _groupSection = back;       // para "volver"
        CanGoBack = true;
    }

    private async Task OpenSearchGroupAsync(SearchFilter kind, GroupListItem g)
    {
        if (g.SourceId == "local")
        {
            var f = kind switch
            {
                SearchFilter.Albums => new TrackFilter(AlbumId: g.Row.Id),
                SearchFilter.Artists => new TrackFilter(ArtistId: g.Row.Id),
                _ => new TrackFilter(),
            };
            Header = g.Name;
            CanGoBack = true;
            SetPlaylistFavoriteCtx(g.ToFavoriteEntry());
            if (kind == SearchFilter.Playlists)
            {
                _openPlaylist = g.Row.Id;
                ShowTracksPaged(_playlists.Tracks(g.Row.Id));
            }
            else
            {
                ShowTracksPaged(_repo.Tracks(f));
            }
            return;
        }

        if (kind == SearchFilter.Playlists && g.RemotePlaylist is { } pl)
        {
            var ctx = new FavoriteItemEntry(FavoriteKind.Playlist, pl.Service, pl.Id, pl.Name, pl.TrackCount, pl.Owner, pl.CoverUrl);
            await OpenPagedRemoteTracksAsync(pl.Name, offset => Online.PlaylistTracksPageAsync(pl, offset, PageSize), ctx);
            return;
        }
        if (kind == SearchFilter.Albums && g.RemoteAlbum is { } alb)
        {
            var ctx = new FavoriteItemEntry(FavoriteKind.Album, alb.Service, alb.Id, alb.Title, alb.TrackCount, g.Extra, alb.CoverUrl);
            await OpenPagedRemoteTracksAsync(alb.Title, offset => Online.AlbumTracksPageAsync(alb, offset, PageSize), ctx);
            return;
        }
        if (kind == SearchFilter.Artists && g.RemoteArtist is { } art)
        {
            var ctx = new FavoriteItemEntry(FavoriteKind.Artist, art.Service, art.Id, art.Name, 0, null, art.CoverUrl);
            await OpenPagedRemoteTracksAsync(art.Name, async offset =>
            {
                if (offset > 0) return new TrackRowPage([], 0, offset, PageSize, false);
                var list = await Online.ArtistTracksAsync(art);
                return new TrackRowPage(list, list.Count, 0, PageSize, false);
            }, ctx);
        }
    }

    private readonly List<GroupListItem> _savedSearchGroups = [];

    [RelayCommand]
    private void Back()
    {
        SetPlaylistFavoriteCtx(null);
        ResetPagination();
        if (CanGoBack)
        {
            if (_searchGroupKind is not null && !ShowGroups)
            {
                Header = _lastSearchHeader;
                CanGoBack = false;
                Groups.Clear();
                foreach (var g in _savedSearchGroups) Groups.Add(g);
                ShowGroups = true;
                IsEmpty = Groups.Count == 0;
                OnPropertyChanged(nameof(EmptyText));
                return;
            }
            if (_groupSection is { } s)
            {
                _isNavigatingBack = true;
                try { LoadSection(s); }
                finally { _isNavigatingBack = false; OnPropertyChanged(nameof(CanNavigateBack)); }
                return;
            }
        }
        if (_navHistory.Count == 0)
        {
            _isNavigatingBack = true;
            try
            {
                if (ShowAccounts || ShowAppearance || ShowLyrics || ShowVisualizer) GoMenu();
                else GoHome();
            }
            finally
            {
                _isNavigatingBack = false;
                OnPropertyChanged(nameof(CanNavigateBack));
            }
            return;
        }
        var prev = _navHistory.Pop();
        _isNavigatingBack = true;
        try
        {
            switch (prev.Kind)
            {
                case NavViewKind.Home:
                    SelectedHomeSource = prev.HomeSource;
                    GoHome();
                    break;
                case NavViewKind.Menu:
                    GoMenu();
                    break;
                case NavViewKind.Search:
                    SearchText = prev.SearchText;
                    GoSearch();
                    break;
                case NavViewKind.Section when prev.Section is { } sec:
                    SelectedHomeSource = prev.HomeSource;
                    var nav = N(sec);
                    if (SelectedNav == nav) LoadSection(sec);
                    else SelectedNav = nav;
                    break;
            }
        }
        finally
        {
            _isNavigatingBack = false;
            OnPropertyChanged(nameof(CanNavigateBack));
        }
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
        _pageCts?.Cancel();
        _searchGroupKind = null;
        _savedSearchGroups.Clear();
        SetPlaylistFavoriteCtx(null);
        Tracks.Clear();
        Groups.Clear();
        ResetPagination();

        InSearchMode = true;
        ShowHome = ShowMenu = ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = false;
        Tab = 2;
        CanGoBack = false;
        ShowPlaylistTools = false;
        HeaderLogo = null;
        HeaderGlyph = "\uE721";
        HeaderColor = "#4A90D9";

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            _ = RunSearchAsync(immediate: true);
            return;
        }

        Header = Loc.T("Buscar");
        ShowGroups = false;
        IsEmpty = true;
        Status = "";
        OnPropertyChanged(nameof(EmptyText));
    }

    partial void OnSearchTextChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            InSearchMode = true;
            Tab = 2;
        }
        OnPropertyChanged(nameof(ShowSearchFilters));
        OnPropertyChanged(nameof(EmptyText));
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
        SetPlaylistFavoriteCtx(null);

        if (q.Length == 0)
        {
            _searchGroupKind = null;
            _savedSearchGroups.Clear();
            ResetPagination();
            if (!InSearchMode && src == SearchSource.Local)
            {
                if (SelectedNav is { } n && n.Section is not (Section.Spotify or Section.Tidal)) LoadSection(n.Section);
                else LoadSection(Section.Songs);
                return;
            }
            Header = Loc.T("Buscar");
            HeaderLogo = null;
            CanGoBack = false;
            Tracks.Clear();
            Groups.Clear();
            ShowGroups = false;
            IsEmpty = true;
            Status = "";
            OnPropertyChanged(nameof(EmptyText));
            return;
        }

        if (src != SearchSource.Local && !immediate)
        {
            try { await Task.Delay(420, cts.Token); }
            catch (OperationCanceledException) { return; }
        }

        ShowHome = ShowMenu = ShowSound = ShowVisualizer = ShowLyrics = ShowAppearance = ShowAccounts = false;
        InSearchMode = true;
        Tab = 2;
        HeaderLogo = null;
        HeaderGlyph = "\uE721";
        HeaderColor = "#4A90D9";
        CanGoBack = false;
        ShowPlaylistTools = false;
        _searchGroupKind = null;
        _savedSearchGroups.Clear();

        var searchHeader = Loc.F("Buscar: «{0}»", q);
        _lastSearchHeader = searchHeader;

        if (src == SearchSource.Local)
        {
            Header = searchHeader;
            Status = "";
            ShowLocalSearchResults(q, filter);
            return;
        }

        var label = SelectedSource.Label;
        Status = Loc.F("Buscando «{0}» en {1}…", q, label);
        Tracks.Clear(); Groups.Clear(); ResetPagination();
        try
        {
            var localTask = src == SearchSource.All
                ? Task.Run<(IReadOnlyList<TrackRow> Tracks, IReadOnlyList<GroupListItem> Groups)?>(() => LocalSearchSnapshot(q, filter), cts.Token)
                : null;
            var remoteTask = Online.SearchAsync(src, q, filter, cts.Token);
            var res = await remoteTask;
            var localRes = localTask is not null ? await localTask : null;
            if (cts.Token.IsCancellationRequested || SearchText.Trim() != q || SelectedSource.Source != src) return;

            Header = searchHeader;
            if (filter == SearchFilter.Tracks || src == SearchSource.YouTube)
            {
                var remoteRows = res.Tracks.Select(Online.Register).ToList();
                var combined = localRes is { Tracks.Count: > 0 }
                    ? InterleaveTrackRows(localRes.Value.Tracks, remoteRows)
                    : remoteRows;
                ShowTracksPaged(combined);
                Status = Tracks.Count == 0 ? Loc.T("Sin resultados en línea.") : "";
                return;
            }

            _searchGroupKind = filter;
            BuildRemoteAndLocalSearchGroups(filter, src == SearchSource.All, localRes?.Groups ?? [], res);
            Status = Groups.Count == 0 ? Loc.T("Sin resultados en línea.") : "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Status = ""; IsEmpty = true; OnPropertyChanged(nameof(EmptyText)); ShowToast(ex.Message, ToastKind.Error); }
    }

    private void ShowLocalSearchResults(string q, SearchFilter filter)
    {
        if (filter == SearchFilter.Tracks) { ShowTracksPaged(_repo.Search(q)); return; }
        var list = LocalGroupMatches(q, filter, showBadge: false);
        _groupSection = filter switch { SearchFilter.Albums => Section.Albums, SearchFilter.Artists => Section.Artists, _ => Section.Playlists };
        _searchGroupKind = filter;
        _savedSearchGroups.Clear();
        _savedSearchGroups.AddRange(list);
        Groups.Clear(); foreach (var g in list) Groups.Add(g);
        ShowGroups = true; IsEmpty = Groups.Count == 0; OnPropertyChanged(nameof(EmptyText));
    }

    private (IReadOnlyList<TrackRow> Tracks, IReadOnlyList<GroupListItem> Groups) LocalSearchSnapshot(string q, SearchFilter filter) =>
        filter == SearchFilter.Tracks
            ? (_repo.Search(q), [])
            : ([], LocalGroupMatches(q, filter, showBadge: true));

    private IReadOnlyList<GroupListItem> LocalGroupMatches(string q, SearchFilter filter, bool showBadge) => filter switch
    {
        SearchFilter.Albums => _repo.Albums()
            .Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(g => new GroupListItem(g, "local", showBadge, FavoriteKind.Album, IsFavorite(FavoriteKind.Album, "local", g.Id.ToString()), g.Id.ToString()))
            .ToList(),
        SearchFilter.Artists => _repo.Artists()
            .Where(g => g.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(g => new GroupListItem(g, "local", showBadge, FavoriteKind.Artist, IsFavorite(FavoriteKind.Artist, "local", g.Id.ToString()), g.Id.ToString()))
            .ToList(),
        SearchFilter.Playlists => _playlists.List()
            .Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(p =>
            {
                var pid = p.Id.ToString();
                return new GroupListItem(new GroupRow(p.Id, p.Name, p.Count), "local", showBadge, FavoriteKind.Playlist, IsFavorite(FavoriteKind.Playlist, "local", pid), pid);
            })
            .ToList(),
        _ => [],
    };

    private static IReadOnlyList<TrackRow> InterleaveTrackRows(IReadOnlyList<TrackRow> a, IReadOnlyList<TrackRow> b)
    {
        var merged = new List<TrackRow>(a.Count + b.Count);
        var max = Math.Max(a.Count, b.Count);
        for (int i = 0; i < max; i++)
        {
            if (i < a.Count) merged.Add(a[i]);
            if (i < b.Count) merged.Add(b[i]);
        }
        return merged;
    }

    private void BuildRemoteAndLocalSearchGroups(SearchFilter filter, bool showBadge, IReadOnlyList<GroupListItem> localGroups, SearchResults res)
    {
        var items = new List<GroupListItem>(localGroups);
        switch (filter)
        {
            case SearchFilter.Albums:
                foreach (var a in res.Albums)
                {
                    var extra = string.Join(" · ", new[] { a.Artist, a.Year?.ToString() }.Where(s => !string.IsNullOrEmpty(s)));
                    items.Add(new GroupListItem(new GroupRow(0, a.Title, a.TrackCount, extra), a.Service, showBadge, FavoriteKind.Album, IsFavorite(FavoriteKind.Album, a.Service, a.Id), a.Id, a.CoverUrl, remoteAlbum: a));
                }
                break;
            case SearchFilter.Artists:
                foreach (var a in res.Artists)
                    items.Add(new GroupListItem(new GroupRow(0, a.Name, 0), a.Service, showBadge, FavoriteKind.Artist, IsFavorite(FavoriteKind.Artist, a.Service, a.Id), a.Id, a.CoverUrl, remoteArtist: a));
                break;
            case SearchFilter.Playlists:
                foreach (var p in res.Playlists)
                    items.Add(new GroupListItem(new GroupRow(0, p.Name, p.TrackCount, p.Owner), p.Service, showBadge, FavoriteKind.Playlist, IsFavorite(FavoriteKind.Playlist, p.Service, p.Id), p.Id, p.CoverUrl, remotePlaylist: p));
                break;
        }
        _savedSearchGroups.Clear();
        _savedSearchGroups.AddRange(items);
        Groups.Clear();
        foreach (var item in items) Groups.Add(item);
        ShowGroups = true;
        IsEmpty = Groups.Count == 0;
        OnPropertyChanged(nameof(EmptyText));
    }

    private void ResetPagination()
    {
        _localPagedAll = null;
        _remotePageLoader = null;
        CurrentPage = 1;
        TotalPages = 1;
        TotalTrackCount = 0;
        ShowPagination = false;
    }

    private void ShowTracksPaged(IReadOnlyList<TrackRow> rows, int page = 1)
    {
        _remotePageLoader = null;
        _localPagedAll = rows;
        var total = rows.Count;
        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)PageSize));
        var safePage = Math.Clamp(page, 1, totalPages);
        var offset = (safePage - 1) * PageSize;
        ApplyTrackPage(rows.Skip(offset).Take(PageSize).ToList(), safePage, totalPages, total, offset);
    }

    private async Task OpenPagedRemoteTracksAsync(string header, Func<int, Task<TrackRowPage>> fetchPage, FavoriteItemEntry? favoriteCtx = null, int page = 1)
    {
        _pageCts?.Cancel();
        _pageCts?.Dispose();
        var cts = new CancellationTokenSource();
        _pageCts = cts;

        _localPagedAll = null;
        _remotePageLoader = fetchPage;
        SetPlaylistFavoriteCtx(favoriteCtx);
        Header = header;
        CanGoBack = true;
        ShowPlaylistTools = false;
        Tracks.Clear();
        ShowGroups = false;
        IsEmpty = false;
        Status = page == 1 ? Loc.F("Cargando «{0}»…", header) : Loc.F("Cargando página {0}…", page);

        try
        {
            var offset = (page - 1) * PageSize;
            var res = await fetchPage(offset);
            if (cts.Token.IsCancellationRequested || Header != header) return;
            var effectiveTotal = Math.Max(res.Total, res.Offset + res.Tracks.Count + (res.HasMore ? 1 : 0));
            var totalPages = Math.Max(1, (int)Math.Ceiling(effectiveTotal / (double)PageSize));
            ApplyTrackPage(res.Tracks, page, totalPages, res.Total, offset);
            Status = res.Tracks.Count == 0 ? Loc.T("Sin pistas para mostrar.") : "";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Status = "";
            IsEmpty = Tracks.Count == 0;
            OnPropertyChanged(nameof(EmptyText));
            ShowToast(ex.Message, ToastKind.Error);
        }
    }

    private void ApplyTrackPage(IReadOnlyList<TrackRow> slice, int page, int totalPages, int totalCount, int offset)
    {
        Tracks.Clear();
        var i = offset + 1;
        foreach (var r in slice) Tracks.Add(new TrackItem(r, i++, IsTrackFavorite(r)));
        ShowGroups = false;
        IsEmpty = Tracks.Count == 0;
        CurrentPage = page;
        TotalPages = totalPages;
        TotalTrackCount = totalCount;
        ShowPagination = totalPages > 1 || page > 1;
        OnPropertyChanged(nameof(EmptyText));
    }

    [RelayCommand]
    private async Task PrevPageAsync()
    {
        if (!HasPrevPage) return;
        await GoToPageAsync(CurrentPage - 1);
    }

    [RelayCommand]
    private async Task NextPageAsync()
    {
        if (!HasNextPage) return;
        await GoToPageAsync(CurrentPage + 1);
    }

    private async Task GoToPageAsync(int page)
    {
        if (_localPagedAll is not null)
        {
            ShowTracksPaged(_localPagedAll, page);
            return;
        }
        if (_remotePageLoader is not null)
            await OpenPagedRemoteTracksAsync(Header, _remotePageLoader, _currentFavoriteCtx, page);
    }

    // ---- listas y cola ----
    public IReadOnlyList<TrackRow> AllLocalTracks() => _repo.Tracks(new TrackFilter(Sort: TrackSort.Title));
    public IReadOnlyList<PlaylistRow> PlaylistList() => _playlists.List();
    public IReadOnlyList<RemoteList> RemotePlaylistsOf(string serviceId) =>
        _remotePlaylistsCache.TryGetValue(serviceId, out var list) ? list.Where(l => l.Id != "liked").ToList() : [];
    public bool InPlaylist => _openPlaylist is not null;

    public async Task<string?> CreatePlaylistWithTracksAsync(string name, PlaylistTarget target, IReadOnlyList<TrackRow> tracks)
    {
        name = name.Trim();
        if (string.IsNullOrWhiteSpace(name)) return Loc.T("Escribí un nombre para la lista.");

        if (target is PlaylistTarget.Local or PlaylistTarget.All or PlaylistTarget.YouTube)
        {
            var kind = target switch
            {
                PlaylistTarget.All => "universal",
                PlaylistTarget.YouTube => "yt",
                _ => "local",
            };
            var id = _playlists.Create(name, kind);
            if (tracks.Count > 0)
            {
                var entries = BuildPlaylistEntries(tracks, isUniversal: kind is "universal" or "yt");
                if (entries.Count > 0) _playlists.AddEntries(id, entries);
            }
            ShowToast(kind switch
            {
                "universal" => Loc.F("Lista universal «{0}» creada", name),
                "yt" => Loc.F("Lista «{0}» creada en {1}", name, "YouTube"),
                _ => Loc.F("Lista local «{0}» creada", name),
            }, ToastKind.Info);
            if (target == PlaylistTarget.All && SelectedHomeSource != HomeSource.All)
                SelectedHomeSource = HomeSource.All;
            else if (target == PlaylistTarget.Local && SelectedHomeSource is not (HomeSource.All or HomeSource.Local))
                SelectedHomeSource = HomeSource.Local;
            else if (target == PlaylistTarget.YouTube && SelectedHomeSource is not (HomeSource.All or HomeSource.YouTube))
                SelectedHomeSource = HomeSource.YouTube;
            if (_groupSection == Section.Playlists) LoadSection(Section.Playlists);
            return null;
        }

        var svcId = target == PlaylistTarget.Spotify ? "spotify" : "tidal";
        var svc = Accounts.ServiceOf(svcId);
        if (svc is null || !svc.SignedIn)
            return Loc.F("Conectá tu cuenta de {0} en Menú ▸ Cuentas para crear listas ahí.", target == PlaylistTarget.Spotify ? "Spotify" : "TIDAL");

        try
        {
            var created = await svc.CreatePlaylistAsync(name);
            var ids = tracks
                .Select(t => RemoteTrack.ParseUri(t.Path))
                .Where(p => p is not null && string.Equals(p.Value.Service, svcId, StringComparison.OrdinalIgnoreCase))
                .Select(p => p!.Value.Id)
                .ToList();
            if (ids.Count > 0) await svc.AddTracksToPlaylistAsync(created.Id, ids);
            ShowToast(Loc.F("Lista «{0}» creada en {1}", name, svc.Name), ToastKind.Info);
            if (_groupSection == Section.Playlists) LoadSection(Section.Playlists);
            return null;
        }
        catch (Exception ex)
        {
            return ErrorLocalizer.Format(ex.Message);
        }
    }

    private List<PlaylistEntryInput> BuildPlaylistEntries(IEnumerable<TrackRow> rows, bool isUniversal)
    {
        var entries = new List<PlaylistEntryInput>();
        foreach (var row in rows)
        {
            if (row.Id > 0)
            {
                entries.Add(new PlaylistEntryInput(row.Id, null));
            }
            else if (isUniversal && RemoteTrack.ParseUri(row.Path) is var (svc, rid))
            {
                var rt = Online.LookupTrack(row.Path);
                entries.Add(new PlaylistEntryInput(null, new PlaylistRemoteItem(
                    svc,
                    rid,
                    rt?.Title ?? row.Title,
                    rt?.Artist ?? row.Artist ?? "",
                    rt?.Album ?? row.Album,
                    rt?.DurationMs ?? row.DurationMs,
                    rt?.Isrc,
                    rt?.CoverUrl)));
            }
        }
        return entries;
    }

    private IReadOnlyList<TrackRow> PlaylistTracksAsRows(long playlistId)
    {
        var entries = _playlists.Entries(playlistId);
        var rows = new List<TrackRow>(entries.Count);
        foreach (var e in entries)
        {
            if (e.LocalTrack is { } local) rows.Add(local);
            else if (e.RemoteTrack is { } rem)
                rows.Add(Online.Register(new RemoteTrack(rem.Service, rem.RemoteId, rem.Title, rem.Artist, rem.Album, rem.DurationMs, rem.Isrc, rem.CoverUrl)));
        }
        return rows;
    }

    [RelayCommand]
    private async Task CreatePlaylistAsync()
    {
        var name = NewPlaylistName.Trim();
        if (string.IsNullOrWhiteSpace(name) || CreatingPlaylist) return;
        var target = SelectedPlaylistTarget.Target;

        if (target is PlaylistTarget.Local or PlaylistTarget.All or PlaylistTarget.YouTube)
        {
            var kind = target switch
            {
                PlaylistTarget.All => "universal",
                PlaylistTarget.YouTube => "yt",
                _ => "local",
            };
            _playlists.Create(name, kind);
            NewPlaylistName = "";
            ShowToast(kind == "universal"
                ? Loc.F("Lista universal «{0}» creada", name)
                : Loc.F("Lista local «{0}» creada", name), ToastKind.Info);
            if (target == PlaylistTarget.All && SelectedHomeSource != HomeSource.All)
                SelectedHomeSource = HomeSource.All;
            else if (target == PlaylistTarget.Local && SelectedHomeSource is not (HomeSource.All or HomeSource.Local))
                SelectedHomeSource = HomeSource.Local;
            LoadSection(Section.Playlists);
            return;
        }

        var svcId = target == PlaylistTarget.Spotify ? "spotify" : "tidal";
        var svc = Accounts.ServiceOf(svcId);
        if (svc is null || !svc.SignedIn)
        {
            ShowToast(Loc.F("Conectá tu cuenta de {0} en Menú ▸ Cuentas para crear listas ahí.", target == PlaylistTarget.Spotify ? "Spotify" : "TIDAL"), ToastKind.Warning);
            return;
        }

        CreatingPlaylist = true;
        try
        {
            await svc.CreatePlaylistAsync(name);
            NewPlaylistName = "";
            ShowToast(Loc.F("Lista «{0}» creada en {1}", name, svc.Name), ToastKind.Info);
            LoadSection(Section.Playlists);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, ToastKind.Error);
        }
        finally
        {
            CreatingPlaylist = false;
        }
    }

    public long CreatePlaylistNamed(string name, string kind = "local") => _playlists.Create(name, kind);

    public void AddToPlaylist(long playlistId, IEnumerable<TrackItem> items)
    {
        var pl = _playlists.Get(playlistId);
        var allowRemote = pl?.Kind is "universal" or "yt";
        var entries = BuildPlaylistEntries(items.Select(i => i.Row), allowRemote);
        if (entries.Count == 0)
        {
            ShowToast(Loc.T("Las pistas en línea solo se pueden agregar a listas universales o de su propio servicio."), ToastKind.Warning);
            return;
        }
        _playlists.AddEntries(playlistId, entries);
        ShowToast(Loc.T("Agregado a la lista"), ToastKind.Info);
    }

    public async Task AddToRemotePlaylistAsync(string serviceId, string playlistId, string playlistName, IEnumerable<TrackItem> items)
    {
        var svc = Accounts.ServiceOf(serviceId);
        if (svc is null || !svc.SignedIn)
        {
            ShowToast(Loc.T("Conectá tu cuenta en Menú ▸ Cuentas."), ToastKind.Warning);
            return;
        }
        var ids = items
            .Select(i => RemoteTrack.ParseUri(i.Row.Path))
            .Where(p => p is not null && string.Equals(p.Value.Service, serviceId, StringComparison.OrdinalIgnoreCase))
            .Select(p => p!.Value.Id)
            .ToList();
        if (ids.Count == 0) return;
        try
        {
            await svc.AddTracksToPlaylistAsync(playlistId, ids);
            ShowToast(Loc.F("Agregado a «{0}»", playlistName), ToastKind.Info);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, ToastKind.Error);
        }
    }

    public void RemoveFromPlaylist(TrackItem t)
    {
        if (_openPlaylist is not { } id) return;
        var globalIndex = (CurrentPage - 1) * PageSize + Tracks.IndexOf(t);
        _playlists.RemoveAt(id, globalIndex);
        ShowTracksPaged(PlaylistTracksAsRows(id), CurrentPage);
    }
    public void DeletePlaylist(GroupListItem g) { if (_groupSection == Section.Playlists && !InPlaylist && (g.SourceId is "local" or "universal" || (g.SourceId == "yt" && g.Row.Id > 0))) { _playlists.Delete(g.Row.Id); LoadSection(Section.Playlists); } }
    public void EnqueueTracks(IEnumerable<TrackItem> items) { foreach (var i in items) _pc?.Enqueue(i.Row); RefreshQueue(); }
    public void PlayNextTracks(IEnumerable<TrackItem> items) { foreach (var i in items.Reverse()) _pc?.PlayNext(i.Row); RefreshQueue(); }
    public void RemoveFromQueue(int i) { _pc?.RemoveAt(i); RefreshQueue(); }
    public void MoveInQueue(int i, int delta) { _pc?.Move(i, i + delta); RefreshQueue(); }
    [RelayCommand] private void ClearQueue() { _pc?.ClearQueue(); RefreshQueue(); ShowToast(Loc.T("Cola vaciada")); }
    [RelayCommand]
    private void AddBookmark()
    {
        if (_pc?.Now is not { } n) return;
        Lyrics.AddBookmark(n.Position);
        ShowToast(Loc.F("Marcador guardado en {0}", TrackItem.Fmt(n.Position)));
    }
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
        var failed = false;
        try
        {
            // Los avances llegan encolados en el hilo de UI y pueden demorarse más que el fin del escaneo: se descartan si ya terminó.
            var prog = new UiProgress(p => { if (Scanning) Status = Loc.F("Escaneando… {0}/{1}", p.Processed, p.Total); });
            var r = await _scanner.ScanAsync(folder, prog);
            msg = Loc.F("Listo: {0} nuevas, {1} actualizadas, {2} quitadas ({3:F1} s)", r.Added, r.Updated, r.Removed, r.Elapsed.TotalSeconds);
        }
        catch (Exception ex) { failed = true; msg = Loc.T("Error al escanear: ") + ErrorLocalizer.Format(ex.Message); }
        Scanning = false;
        Status = "";
        ShowToast(msg, failed ? ToastKind.Error : ToastKind.Info);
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
        if (_pc is not null)
        {
            _pc.Queue.Shuffle = Shuffle; _pc.QueueChanged(); RefreshQueue();
        }
        ShowToast(Shuffle ? Loc.T("Aleatorio activado") : Loc.T("Aleatorio desactivado"));
    }

    [RelayCommand]
    private void CycleRepeat()
    {
        Repeat = Repeat switch { RepeatMode.Off => RepeatMode.All, RepeatMode.All => RepeatMode.One, _ => RepeatMode.Off };
        if (_pc is not null)
        {
            _pc.Queue.Repeat = Repeat; _pc.QueueChanged();
        }
        ShowToast(RepeatTip);
    }

    [RelayCommand] private void ToggleQueue() { ShowQueue = !ShowQueue; if (ShowQueue) RefreshQueue(); }

    [RelayCommand]
    private void ToggleMute()
    {
        if (IsMuted || Volume <= 0.0001)
        {
            var target = _preMuteVolume > 0.01 ? _preMuteVolume : 0.5;
            _suppressMuteSync = true;
            IsMuted = false;
            Volume = target;
            _suppressMuteSync = false;
            ShowToast(Loc.F("Sonido restaurado ({0}%)", (int)Math.Round(target * 100)));
        }
        else
        {
            _preMuteVolume = Volume;
            _suppressMuteSync = true;
            IsMuted = true;
            Volume = 0;
            _suppressMuteSync = false;
            ShowToast(Loc.T("Audio silenciado"));
        }
    }

    public void AdjustVolume(double delta)
    {
        var next = Math.Clamp(Math.Round((Volume + delta) * 100) / 100.0, 0, 1);
        Volume = next;
    }

    public void SeekTo(double ms)
    {
        _pc?.Seek(TimeSpan.FromMilliseconds(ms));
        if (!_applyingRemoteConnect && _pc?.Current is { } cur && RemoteTrack.ParseUri(cur.Path) is ("spotify", _))
            _ = Accounts.Spotify.Api.SyncConnectAsync("seek", positionMs: (long)ms);
    }

    partial void OnIsPlayingChanged(bool value)
    {
        OnPropertyChanged(nameof(PlayGlyph));
        OnPropertyChanged(nameof(PlayPauseTip));
        if (!_applyingRemoteConnect && _pc?.Current is { } cur && RemoteTrack.ParseUri(cur.Path) is ("spotify", _))
            _ = Accounts.Spotify.Api.SyncConnectAsync(value ? "play" : "pause");
    }
    partial void OnVolumeChanged(double value)
    {
        if (!_suppressMuteSync)
        {
            if (value > 0.0001)
            {
                _preMuteVolume = value;
                if (IsMuted) IsMuted = false;
            }
            else if (!IsMuted)
            {
                IsMuted = true;
            }
        }
        OnPropertyChanged(nameof(VolumePercentText));
        OnPropertyChanged(nameof(VolumeGlyph));
        OnPropertyChanged(nameof(MuteTip));
        OnPropertyChanged(nameof(VolumeA11yName));
        Sound?.PullVolume(value);
        if (_player is not null && _fadeBase < 0) _player.Volume = (float)value;
    }

    private void RefreshQueue()
    {
        if (_pc is null) return;
        Queue.Clear();
        var i = 1; foreach (var r in _pc.Queue.Items) Queue.Add(new TrackItem(r, i++));
        OnPropertyChanged(nameof(QueueCount));
        OnPropertyChanged(nameof(HasQueueItems));
        OnPropertyChanged(nameof(QueueCountText));
        OnPropertyChanged(nameof(QueueA11yName));
    }

    private int _connectPollTick;
    private bool _pollingConnect;
    private bool _applyingRemoteConnect;

    private void OnTick()
    {
        if (_pc is null) return;
        try { _pc.Tick(); } catch (Exception ex) { ShowToast(ex.Message, ToastKind.Error); }
        SleepTick();
        if (Accounts.Spotify.Connected && ++_connectPollTick >= 10)
        {
            _connectPollTick = 0;
            if (!_pollingConnect) _ = PollSpotifyConnectAsync();
        }
        if (_pc.Now is not { } n) return;
        DurationMs = Math.Max(1, n.Duration.TotalMilliseconds);
        DurationText = TrackItem.Fmt(n.Duration);
        if (!Seeking) { PositionMs = n.Position.TotalMilliseconds; PositionText = TrackItem.Fmt(n.Position); }
        if (ShowLyrics) Lyrics.Tick(n.Position);
        _lastPos = PositionMs; _lastDur = DurationMs;
    }

    private async Task PollSpotifyConnectAsync()
    {
        _pollingConnect = true;
        try
        {
            var events = await Accounts.Spotify.Api.PollConnectEventsAsync();
            if (events.Count == 0 || _pc is null) return;
            _applyingRemoteConnect = true;
            try
            {
                foreach (var ev in events)
                {
                    if (ev.Kind == "play" && ev.Track is { } rt)
                    {
                        var row = Online.Register(rt);
                        _pc.Play([row], 0, false);
                        if (ev.PositionMs > 0) _pc.Seek(TimeSpan.FromMilliseconds(ev.PositionMs));
                        RefreshQueue();
                    }
                    else if (ev.Kind == "pause") Pause();
                    else if (ev.Kind == "resume") Play();
                    else if (ev.Kind == "seek") _pc.Seek(TimeSpan.FromMilliseconds(ev.PositionMs));
                }
            }
            finally { _applyingRemoteConnect = false; }
        }
        finally { _pollingConnect = false; }
    }

    private string BuildDspTag()
    {
        var active = new List<string>(4);
        if (Sound.EqEnabled) active.Add("EQ");
        if (Sound.ToneEnabled) active.Add(Loc.T("Tono"));
        if (Sound.RevEnabled) active.Add("Reverb");
        if (Sound.RgMode != 0) active.Add("RG");
        if (Sound.Mono || Math.Abs(Sound.Balance) > 0.01 || Sound.Expand > 0.01 || Math.Abs(Sound.TempoPct) > 0.01)
            active.Add("DSP");
        return active.Count switch
        {
            0 => Loc.T("Directo"),
            <= 2 => string.Join("+", active),
            _ => $"DSP ({active.Count})",
        };
    }

    private void UpdateNowFormat(TrackRow? t)
    {
        if (t is null)
        {
            NowFormat = "";
            NowQualityTip = "";
            IsWasapiExclusive = false;
            return;
        }
        var parts = new List<string>(5);
        if (Online.IsRemote(t.Path))
        {
            var svc = RemoteTrack.ParseUri(t.Path)?.Service ?? t.Codec;
            var desc = StreamFormat.DescribeRemote(svc, Online.TryGetStream(t.Path));
            if (!string.IsNullOrWhiteSpace(desc)) parts.Add(desc);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(t.Codec)) parts.Add(t.Codec.ToUpperInvariant());
            if (t.BitDepth is > 0 && t.SampleRate > 0)
                parts.Add($"{t.BitDepth}-bit / {t.SampleRate / 1000.0:0.#} kHz");
            else if (t.BitDepth is > 0)
                parts.Add($"{t.BitDepth}-bit");
            else if (t.SampleRate > 0)
                parts.Add($"{t.SampleRate / 1000.0:0.#} kHz");
            if (t.BitDepth is null or <= 0 && t.BitrateKbps is > 0)
                parts.Add($"{t.BitrateKbps} kbps");
        }
        parts.Add(BuildDspTag());
        if (_player is not null && _player.Output.SampleRate > 0)
        {
            IsWasapiExclusive = _player.Output.Exclusive;
            parts.Add(IsWasapiExclusive ? Loc.T("WASAPI Excl.") : "WASAPI");
        }
        else
        {
            IsWasapiExclusive = false;
        }
        NowFormat = string.Join(" · ", parts);
        NowQualityTip = Loc.F("Calidad de audio: {0}. Clic para abrir Sonido.", NowFormat);
    }

    private void OnTrackReady(TrackRow t)
    {
        if (!ReferenceEquals(_pc?.Current, t)) return;
        UpdateNowFormat(t);
        if (Online.IsRemote(t.Path))
        {
            if (Online.TryGetStream(t.Path) is { IsFallback: true } && Online.LookupTrack(t.Path) is { } fb)
                RecordQuickAccess(new QuickAccessSnapshot("yt", QuickAccessKind.YouTubeTrack, fb.Id, fb.Title, $"{fb.Artist} · yt-dlp", CoverUrl: fb.CoverUrl, Track: fb, UpdatedAt: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
            if (Waveform is null && Online.TryGetReady(t.Path, out var streamUrl, out _))
            {
                var token = _waveCts?.Token ?? CancellationToken.None;
                _ = LoadWaveformAsync(streamUrl, 0, null, _coverGen, token);
            }
        }
    }

    private void RecordQuickAccess(QuickAccessSnapshot snap)
    {
        _quickAccess[snap.Source] = snap;
        HomePersistence.SaveQuickAccess(_settings, _quickAccess);
        if (ShowHome) RefreshHomeView();
    }

    private void RecordPlaybackQuickAccess(TrackRow? t)
    {
        if (t is null) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (t.Id > 0)
        {
            if (t.FolderId > 0 && _repo.Folder(t.FolderId) is { } folder)
                RecordQuickAccess(new QuickAccessSnapshot("local", QuickAccessKind.LocalFolder, folder.Id.ToString(), folder.Name, folder.Extra ?? Loc.T("Local"), CoverUrl: t.Path, FolderId: folder.Id, UpdatedAt: now));
            return;
        }
        if (RemoteTrack.ParseUri(t.Path) is not var (svc, _)) return;
        if (svc == "yt" && Online.LookupTrack(t.Path) is { } rt)
        {
            RecordQuickAccess(new QuickAccessSnapshot("yt", QuickAccessKind.YouTubeTrack, rt.Id, rt.Title, $"{rt.Artist} · YouTube", CoverUrl: rt.CoverUrl, Track: rt, UpdatedAt: now));
            return;
        }
        if (svc is "spotify" or "tidal" && _currentFavoriteCtx is { Kind: FavoriteKind.Playlist } pl && pl.Service == svc)
        {
            var cov = pl.CoverUrl ?? Online.LookupTrack(t.Path)?.CoverUrl;
            RecordQuickAccess(new QuickAccessSnapshot(svc, QuickAccessKind.Playlist, pl.Id, pl.Name, $"{SourceBadgeHelper.Label(svc)} · Playlist", CoverUrl: cov, UpdatedAt: now));
        }
    }

    private async void OnTrackChanged(TrackRow? t)
    {
        // "Al terminar esta pista": si la pista cambió porque la anterior llegó a su fin (no por un salto manual), pausa.
        if (_sleepAtEnd && t is not null && _lastDur > 1 && _lastDur - _lastPos < 2500) { Pause(); SetSleep(-1, notify: false); }
        _nowTrack = t;
        _nowId = t?.Id ?? 0;
        NowRating = t is null ? 0 : (t.Id > 0 ? RatingOf(t) : (IsTrackFavorite(t) ? 5 : 0));
        NowTitle = t?.Title ?? Loc.T("Nada en reproducción");
        NowArtist = t?.Artist ?? "";
        NowAlbum = t?.Album ?? "";
        UpdateNowFormat(t);
        IsPlaying = _pc?.IsPlaying ?? false;
        Lyrics.SetTrack(t);
        RecordPlaybackQuickAccess(t);
        if (!_applyingRemoteConnect && Accounts.Spotify.Connected)
        {
            if (t is not null && RemoteTrack.ParseUri(t.Path) is ("spotify", var sid))
                _ = Accounts.Spotify.Api.SyncConnectAsync("load", sid, 0);
            else
                _ = Accounts.Spotify.Api.SyncConnectAsync("pause");
        }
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
        if (ShowQueue || Queue.Count != (_pc?.Queue.Count ?? 0)) RefreshQueue();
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
        _pageCts?.Cancel(); _pageCts?.Dispose();
        _toastCts?.Cancel(); _toastCts?.Dispose();
        SaveState();
        Sound.Persist();
        _player?.Dispose();
        Accounts.Dispose();
    }
}
