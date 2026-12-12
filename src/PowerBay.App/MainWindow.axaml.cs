using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Interactivity;
using PowerBay.Library;

namespace PowerBay.App;

public partial class MainWindow : Window
{
    private MainViewModel Vm => (MainViewModel)DataContext!;

    public MainWindow()
    {
        InitializeComponent();
        TrackList.DoubleTapped += (_, _) => { if (TrackList.SelectedItem is TrackItem t) Vm.PlayTrack(t); };
        GroupList.DoubleTapped += (_, _) => { if (GroupList.SelectedItem is GroupListItem g) Vm.OpenGroup(g); };
        QueueList.DoubleTapped += (_, _) => { if (QueueList.SelectedIndex >= 0) Vm.PlayQueueAt(QueueList.SelectedIndex); };
        AddFolderButton.Click += OnAddFolder;
        PickYtCookiesButton.Click += OnPickYtCookies;
        CreatePlaylistBackdrop.PointerPressed += (_, _) => Vm.CloseCreatePlaylistCommand.Execute(null);
        PresetSheetBackdrop.PointerPressed += (_, _) => Vm.Sound.CloseSheetCommand.Execute(null);
        CreatePlaylistTrackList.Tapped += (_, e) => { if ((e.Source as Control)?.DataContext is PickableTrackItem item) Vm.ToggleCpTrack(item); };
        CreatePlaylistSearchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Vm.SearchCpTracksCommand.Execute(null); e.Handled = true; } };
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (Vm.ShowCreatePlaylist) { Vm.CloseCreatePlaylistCommand.Execute(null); e.Handled = true; }
            else if (Vm.Sound.SheetOpen) { Vm.Sound.CloseSheetCommand.Execute(null); e.Handled = true; }
        };
        BuildMenus();
        BuildSleepMenu();
        BookmarkList.DoubleTapped += (_, _) => { if (BookmarkList.SelectedItem is BookmarkItem b) Vm.SeekToBookmark(b); };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel m)   // la línea activa de la letra siempre a la vista
                m.Lyrics.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(LyricsViewModel.CurrentIndex) && m.Lyrics.CurrentIndex >= 0) LyricsList.ScrollIntoView(m.Lyrics.CurrentIndex); };
        };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is not MainViewModel vm) return;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.ShowVisualizer)) SyncViz();
                if (e.PropertyName == nameof(MainViewModel.CurrentPage) && vm.Tracks.Count > 0) TrackList.ScrollIntoView(vm.Tracks[0]);
                if (e.PropertyName is nameof(MainViewModel.ShowHome) or nameof(MainViewModel.ShowMenu) or nameof(MainViewModel.ShowSound)
                    or nameof(MainViewModel.ShowAppearance) or nameof(MainViewModel.ShowVisualizer) or nameof(MainViewModel.SelectedNav)) PageEnter();
            };
            vm.Visual.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(VisualizerViewModel.UseProjectM)) SyncViz(); };
        };
        // El seek se aplica al soltar, no mientras se arrastra (el valor sigue a la posición real si no).
        Wave.Scrub += f => { Vm.Seeking = true; Vm.PositionMs = f * Vm.DurationMs; Vm.PositionText = TrackItem.Fmt(TimeSpan.FromMilliseconds(Vm.PositionMs)); };
        Wave.Commit += f => { Vm.SeekTo(f * Vm.DurationMs); Vm.Seeking = false; };
        Wave.ScrubCancelled += () => { Vm.Seeking = false; };
        Wave.HoverChanged += OnWaveHover;
        Wave.Nudge += sec => Vm.SeekByCommand.Execute(sec.ToString(System.Globalization.CultureInfo.InvariantCulture));
        VolumeRow.PointerWheelChanged += OnVolumeWheel;
        ToastBorder.PointerEntered += (_, _) => Vm.SetToastHold(true);
        ToastBorder.PointerExited += (_, _) => Vm.SetToastHold(false);
        ToastBorder.GotFocus += (_, _) => Vm.SetToastHold(true);
        ToastBorder.LostFocus += (_, _) => Vm.SetToastHold(false);
        AddFolderButton2.Click += OnAddFolder;
        HomeList.Tapped += (_, e) => { if ((e.Source as Control)?.DataContext is Category c) Vm.OpenSectionCommand.Execute(c); };
        MenuList.Tapped += (_, e) => { if ((e.Source as Control)?.DataContext is Category c) Vm.OpenSectionCommand.Execute(c); };
        AlphaBar.AddHandler(PointerPressedEvent, OnAlpha, RoutingStrategies.Bubble, handledEventsToo: true);
        AlphaBar.AddHandler(PointerMovedEvent, (s, e) => { if (e.GetCurrentPoint(AlphaBar).Properties.IsLeftButtonPressed) OnAlpha(s, e); }, RoutingStrategies.Bubble, handledEventsToo: true);
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel m)
            {
                m.FocusSearchRequested += () => { SearchBox.Focus(); SearchBox.SelectAll(); };
                m.FocusCreatePlaylistRequested += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => CreatePlaylistNameBox.Focus());
            }
        };
        SearchBox.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Vm.RunSearchCommand.Execute(null); e.Handled = true; } };
        SizeChanged += (_, _) => { UpdateQueueLayout(); UpdatePlayerDensity(); };
        Opened += (_, _) => { FitToScreen(); SyncNativeTitleBarTheme(); };
        ThemeService.Changed += SyncNativeTitleBarTheme;
        Closed += (_, _) => ThemeService.Changed -= SyncNativeTitleBarTheme;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    /// <summary>Sincroniza los botones nativos de la barra de título de Windows (minimizar/maximizar/cerrar) con el tema activo.</summary>
    private void SyncNativeTitleBarTheme()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (TryGetPlatformHandle()?.Handle is not { } hwnd || hwnd == IntPtr.Zero) return;
        var dark = ThemeService.IsLight ? 0 : 1;
        _ = DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, sizeof(int));
    }

    // Ancho que la ventana mínima (960) le deja al contenido sin cola: la cola acoplada nunca lo achica más.
    private const double MinContentWidth = 520;

    // Con espacio, la cola es una columna propia a todo el alto; si no, flota sobre la página (sin tapar la barra de pestañas).
    private void UpdateQueueLayout()
    {
        var overlay = ClientSize.Width - RootGrid.ColumnDefinitions[0].Width.Value - QueuePanel.Width < MinContentWidth;
        Grid.SetColumn(QueuePanel, overlay ? 0 : 1);
        Grid.SetRowSpan(QueuePanel, overlay ? 1 : 2);
        QueuePanel.HorizontalAlignment = overlay ? Avalonia.Layout.HorizontalAlignment.Right : Avalonia.Layout.HorizontalAlignment.Stretch;
        QueuePanel.CornerRadius = overlay ? new Avalonia.CornerRadius(0, 0, 0, 24) : default;
        QueuePanel.BoxShadow = overlay ? Avalonia.Media.BoxShadows.Parse("-12 0 40 0 #80000000") : default;
    }

    private void OnWaveHover(double? frac, double x, double width)
    {
        if (frac is not { } f || width <= 0 || Vm.DurationMs <= 1)
        {
            WaveTooltip.IsVisible = false;
            return;
        }
        WaveTooltipText.Text = TrackItem.Fmt(TimeSpan.FromMilliseconds(f * Vm.DurationMs));
        WaveTooltip.IsVisible = true;
        var tipW = WaveTooltip.Bounds.Width > 0 ? WaveTooltip.Bounds.Width : 48;
        var clampedLeft = Math.Clamp(x - tipW / 2, 0, Math.Max(0, width - tipW));
        WaveTooltip.RenderTransform = new Avalonia.Media.TranslateTransform(clampedLeft, 0);
    }

    private void OnVolumeWheel(object? sender, PointerWheelEventArgs e)
    {
        var step = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 0.01 : 0.05;
        Vm.AdjustVolume(e.Delta.Y > 0 ? step : -step);
        e.Handled = true;
    }

    // Por debajo de este alto de cliente, el reproductor se compacta para dejarle lugar a la portada sin solapar controles.
    private const double CompactPlayerHeight = 700;

    private void UpdatePlayerDensity()
    {
        var compact = ClientSize.Height < CompactPlayerHeight;
        PlayerGrid.Margin = compact ? new Avalonia.Thickness(20, 12, 20, 10) : new Avalonia.Thickness(24, 18, 24, 14);
        CoverFrame.MaxWidth = compact ? 220 : 340;
        CoverFrame.MaxHeight = compact ? 220 : 340;
        Wave.Height = compact ? 38 : 52;
        WaveSection.Margin = compact ? new Avalonia.Thickness(0, 8, 0, 0) : new Avalonia.Thickness(0, 14, 0, 0);
        Transport.Margin = compact ? new Avalonia.Thickness(0, 6, 0, 0) : new Avalonia.Thickness(0, 10, 0, 0);
        UtilBar.Margin = compact ? new Avalonia.Thickness(0, 8, 0, 0) : new Avalonia.Thickness(0, 12, 0, 0);
    }

    // El tamaño de diseño (1240×780) no entra en pantallas chicas o con escalado alto (p. ej. 1080p al 150 %):
    // al abrir, se ajusta al área de trabajo del monitor y se centra, para que nada quede bajo la barra de tareas.
    private void FitToScreen()
    {
        if (Screens.ScreenFromWindow(this) is not { } screen || FrameSize is not { } frame) return;
        var area = screen.WorkingArea.ToRect(screen.Scaling);
        var chromeW = frame.Width - ClientSize.Width;   // bordes y barra de título
        var chromeH = frame.Height - ClientSize.Height;
        var maxW = area.Width - chromeW;
        var maxH = area.Height - chromeH;
        if (Width <= maxW && Height <= maxH) return;
        Width = Math.Max(MinWidth, Math.Min(Width, maxW));
        Height = Math.Max(MinHeight, Math.Min(Height, maxH));
        var left = area.X + Math.Max(0, (area.Width - (Width + chromeW)) / 2);
        var top = area.Y + Math.Max(0, (area.Height - (Height + chromeH)) / 2);
        Position = new Avalonia.PixelPoint((int)(left * screen.Scaling), (int)(top * screen.Scaling));
    }

    // Índice A–Z: salta a la primera fila cuyo nombre empieza por la letra (o a un dígito/símbolo para "#").
    private void OnAlpha(object? sender, PointerEventArgs e)
    {
        var h = AlphaBar.Bounds.Height;
        if (h <= 0 || !e.GetCurrentPoint(AlphaBar).Properties.IsLeftButtonPressed) return;
        var idx = Math.Clamp((int)(e.GetPosition(AlphaBar).Y / h * Vm.Alphabet.Length), 0, Vm.Alphabet.Length - 1);
        var ch = Vm.Alphabet[idx][0];
        bool Match(string? n)
        {
            var c = n is { Length: > 0 } ? char.ToUpperInvariant(n.TrimStart()[0]) : '#';
            return ch == '#' ? !char.IsLetter(c) : c == ch;
        }
        if (Vm.ShowGroups) { var i = Vm.Groups.ToList().FindIndex(g => Match(g.Name)); if (i >= 0) GroupList.ScrollIntoView(Vm.Groups[i]); }
        else { var i = Vm.Tracks.ToList().FindIndex(t => Match(t.Title)); if (i >= 0) TrackList.ScrollIntoView(Vm.Tracks[i]); }
    }

    // Menús contextuales: los de "Agregar a lista" se rearman al abrirse para reflejar las listas existentes.
    private void BuildMenus()
    {
        var tracks = new ContextMenu();
        var next = new MenuItem { Header = Loc.T("Reproducir a continuación") };
        var enq = new MenuItem { Header = Loc.T("Agregar a la cola") };
        var toList = new MenuItem { Header = Loc.T("Agregar a lista") };
        var fromList = new MenuItem { Header = Loc.T("Quitar de esta lista") };
        var tags = new MenuItem { Header = Loc.T("Editar etiquetas…") };
        IEnumerable<TrackItem> Sel() => TrackList.SelectedItems?.OfType<TrackItem>().ToList() ?? [];
        next.Click += (_, _) => Vm.PlayNextTracks(Sel());
        enq.Click += (_, _) => Vm.EnqueueTracks(Sel());
        fromList.Click += (_, _) => { if (TrackList.SelectedItem is TrackItem t) Vm.RemoveFromPlaylist(t); };
        tags.Click += async (_, _) => { if (TrackList.SelectedItem is TrackItem t) { if (await new TagEditorWindow(t.Row).ShowDialog<bool>(this)) Vm.Refresh(); } };
        var sep = new Separator();
        tracks.Items.Add(next); tracks.Items.Add(enq); tracks.Items.Add(toList); tracks.Items.Add(fromList); tracks.Items.Add(sep); tracks.Items.Add(tags);
        tracks.Opening += (_, _) =>
        {
            var selected = Sel().ToList();
            var hasLocal = selected.Any(x => x.Row.Id > 0);
            var hasRemote = selected.Any(x => x.IsRemote);
            var hasSpotify = selected.Any(x => x.SourceId == "spotify");
            var hasTidal = selected.Any(x => x.SourceId == "tidal");
            fromList.IsVisible = Vm.InPlaylist;
            toList.IsVisible = selected.Count > 0;
            tags.IsVisible = hasLocal;
            sep.IsVisible = hasLocal;
            toList.Items.Clear();

            foreach (var p in Vm.PlaylistList())
            {
                var isUniv = string.Equals(p.Kind, "universal", StringComparison.OrdinalIgnoreCase);
                if (!isUniv && !hasLocal) continue;
                var mi = new MenuItem { Header = isUniv ? $"{p.Name} ({Loc.T("Universal")})" : p.Name };
                var id = p.Id;
                mi.Click += (_, _) => Vm.AddToPlaylist(id, Sel());
                toList.Items.Add(mi);
            }
            if (hasSpotify)
            {
                var spLists = Vm.RemotePlaylistsOf("spotify");
                if (spLists.Count > 0 && toList.Items.Count > 0) toList.Items.Add(new Separator());
                foreach (var sp in spLists)
                {
                    var mi = new MenuItem { Header = $"{sp.Name} (Spotify)" };
                    var pid = sp.Id; var pname = sp.Name;
                    mi.Click += (_, _) => _ = Vm.AddToRemotePlaylistAsync("spotify", pid, pname, Sel());
                    toList.Items.Add(mi);
                }
            }
            if (hasTidal)
            {
                var tdLists = Vm.RemotePlaylistsOf("tidal");
                if (tdLists.Count > 0 && toList.Items.Count > 0) toList.Items.Add(new Separator());
                foreach (var td in tdLists)
                {
                    var mi = new MenuItem { Header = $"{td.Name} (TIDAL)" };
                    var pid = td.Id; var pname = td.Name;
                    mi.Click += (_, _) => _ = Vm.AddToRemotePlaylistAsync("tidal", pid, pname, Sel());
                    toList.Items.Add(mi);
                }
            }
            if (toList.Items.Count > 0) toList.Items.Add(new Separator());
            var nw = new MenuItem { Header = hasRemote ? Loc.T("Lista universal nueva con estas pistas") : Loc.T("Lista nueva con estas pistas") };
            nw.Click += (_, _) =>
            {
                var n = Loc.F("Lista {0:yyyy-MM-dd HH:mm}", DateTime.Now);
                Vm.AddToPlaylist(Vm.CreatePlaylistNamed(n, hasRemote ? "universal" : "local"), Sel());
            };
            toList.Items.Add(nw);
        };
        TrackList.ContextMenu = tracks;

        var q = new ContextMenu();
        var up = new MenuItem { Header = Loc.T("Subir") }; var down = new MenuItem { Header = Loc.T("Bajar") }; var rm = new MenuItem { Header = Loc.T("Quitar de la cola") };
        up.Click += (_, _) => { var i = QueueList.SelectedIndex; if (i > 0) { Vm.MoveInQueue(i, -1); QueueList.SelectedIndex = i - 1; } };
        down.Click += (_, _) => { var i = QueueList.SelectedIndex; if (i >= 0 && i < Vm.Queue.Count - 1) { Vm.MoveInQueue(i, 1); QueueList.SelectedIndex = i + 1; } };
        rm.Click += (_, _) => { if (QueueList.SelectedIndex >= 0) Vm.RemoveFromQueue(QueueList.SelectedIndex); };
        q.Items.Add(up); q.Items.Add(down); q.Items.Add(rm);
        QueueList.ContextMenu = q;

        var g = new ContextMenu();
        var del = new MenuItem { Header = Loc.T("Eliminar lista") };
        del.Click += (_, _) => { if (GroupList.SelectedItem is GroupListItem r) Vm.DeletePlaylist(r); };
        g.Items.Add(del);
        g.Opening += (_, e) => { if (!Vm.ShowPlaylistTools || GroupList.SelectedItem is not GroupListItem { SourceId: "local" or "universal" }) e.Cancel = true; };
        GroupList.ContextMenu = g;
    }

    private void OnQuickAccessClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: QuickAccessItem qa })
            Vm.OpenQuickAccessCommand.Execute(qa);
    }

    private void OnGroupFavoriteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: GroupListItem g })
            Vm.ToggleGroupFavoriteCommand.Execute(g);
        e.Handled = true;
    }

    private void OnTrackFavoriteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: TrackItem t })
            Vm.ToggleTrackFavoriteCommand.Execute(t);
        e.Handled = true;
    }

    private void OnTrackAddToPlaylistClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: TrackItem t } btn) return;
        var flyout = new MenuFlyout();
        var isLocal = t.Row.Id > 0;

        foreach (var p in Vm.PlaylistList())
        {
            var isUniv = string.Equals(p.Kind, "universal", StringComparison.OrdinalIgnoreCase);
            if (!isUniv && !isLocal) continue;
            var mi = new MenuItem { Header = isUniv ? $"{p.Name} ({Loc.T("Universal")})" : p.Name };
            var id = p.Id;
            mi.Click += (_, _) => Vm.AddToPlaylist(id, [t]);
            flyout.Items.Add(mi);
        }

        if (t.SourceId is "spotify" or "tidal")
        {
            var remotes = Vm.RemotePlaylistsOf(t.SourceId);
            if (remotes.Count > 0 && flyout.Items.Count > 0) flyout.Items.Add(new Separator());
            var svcLabel = t.SourceId == "spotify" ? "Spotify" : "TIDAL";
            foreach (var rp in remotes)
            {
                var mi = new MenuItem { Header = $"{rp.Name} ({svcLabel})" };
                var pid = rp.Id; var pname = rp.Name; var svcId = t.SourceId;
                mi.Click += (_, _) => _ = Vm.AddToRemotePlaylistAsync(svcId, pid, pname, [t]);
                flyout.Items.Add(mi);
            }
        }

        if (flyout.Items.Count > 0) flyout.Items.Add(new Separator());
        var createMi = new MenuItem { Header = Loc.T("+ Crear lista nueva…") };
        createMi.Click += (_, _) =>
        {
            var defaultTarget = t.SourceId switch
            {
                "spotify" => PlaylistTarget.Spotify,
                "tidal" => PlaylistTarget.Tidal,
                "yt" => PlaylistTarget.YouTube,
                "local" => PlaylistTarget.Local,
                _ => PlaylistTarget.All,
            };
            Vm.OpenCreatePlaylist(defaultTarget, [t.Row]);
        };
        flyout.Items.Add(createMi);

        flyout.ShowAt(btn);
        e.Handled = true;
    }

    // Temporizador de sueño: menú propio (el chip abre la lista de plazos).
    private void BuildSleepMenu()
    {
        var f = new MenuFlyout();
        void Add(string text, int min) { var mi = new MenuItem { Header = text }; mi.Click += (_, _) => Vm.SetSleep(min); f.Items.Add(mi); }
        foreach (var m in new[] { 5, 10, 15, 30, 45, 60, 90 }) Add(Loc.F("{0} minutos", m), m);
        Add(Loc.T("Al terminar esta pista"), 0);
        f.Items.Add(new Separator());
        Add(Loc.T("Desactivar"), -1);
        SleepButton.Flyout = f;
    }

    // Cambio de página: el contenido entra con fundido y un deslizamiento corto hacia arriba (~220 ms, desacelera).
    private bool _enterQueued;
    private void PageEnter()
    {
        if (_enterQueued) return;
        _enterQueued = true;   // varias propiedades cambian a la vez: una sola animación
        Page.Transitions ??= new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new Avalonia.Animation.Easings.CubicEaseOut() },
            new Avalonia.Animation.TransformOperationsTransition { Property = RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(220), Easing = new Avalonia.Animation.Easings.CubicEaseOut() },
        };
        var from = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(22px)");
        var to = Avalonia.Media.Transformation.TransformOperations.Parse("translateY(0px)");
        var t = Page.Transitions; Page.Transitions = null;   // salto inicial sin animar
        Page.Opacity = 0; Page.RenderTransform = from;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _enterQueued = false;
            Page.Transitions = t;
            Page.Opacity = 1; Page.RenderTransform = to;
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    private ProjectMHost? _host;

    // El hilo de render de projectM solo existe mientras la página del visualizador está visible en modo projectM.
    private void SyncViz()
    {
        var want = Vm.ShowVisualizer && Vm.Visual.UseProjectM && Vm.Engine is not null;
        if (want && _host is null)
        {
            var dirs = new List<string> { Path.Combine(AppContext.BaseDirectory, "presets"), Path.Combine(Vm.DataDir, "presets") };
            _host = new ProjectMHost { Engine = Vm.Engine, PresetDir = string.Join(';', dirs.Where(Directory.Exists)) };
            _host.VizChanged += v => Vm.Visual.SetViz(v, _host?.Error);
            VizSlot.Child = _host;
        }
        else if (!want && _host is not null)
        {
            VizSlot.Child = null;   // desanclar destruye la ventana nativa y detiene el hilo
            Vm.Visual.SetViz(null, null);
            _host = null;
        }
    }

    private async void OnAddFolder(object? sender, RoutedEventArgs e)
    {
        var r = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = Loc.T("Elegí una carpeta con música"), AllowMultiple = false });
        if (r.Count > 0 && r[0].TryGetLocalPath() is { } p) await Vm.ScanAsync(p);
    }

    private async void OnPickYtCookies(object? sender, RoutedEventArgs e)
    {
        var r = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.T("Elegir cookies.txt de YouTube"),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("cookies.txt") { Patterns = ["*.txt"] }],
        });
        if (r.Count > 0 && r[0].TryGetLocalPath() is { } p)
        {
            Vm.Accounts.YouTube.CookiesFilePath = p;
            Vm.Accounts.YouTube.ConnectCommand.Execute(null);
        }
    }
}
