using System.Text.Json;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using PowerBay.Library;
using PowerBay.Streaming;

namespace PowerBay.App;

public enum HomeSource { All, Local, Spotify, Tidal, YouTube }

public enum PlaylistTarget { All, Local, Spotify, Tidal, YouTube }

public sealed record PlaylistTargetOption(PlaylistTarget Target, string Label)
{
    public override string ToString() => Label;
}

/// <summary>Fila seleccionable de canción dentro del panel integrado Crear lista.</summary>
public sealed partial class PickableTrackItem(TrackRow row, bool isSelected = false) : ObservableObject
{
    public TrackRow Row { get; } = row;
    public string Key => Row.Id > 0 ? $"local:{Row.Id}" : Row.Path;
    public string Title => Row.Title;
    public string Subtitle => string.Join(" · ", new[] { Row.Artist, Row.Album }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string Duration => TrackItem.Fmt(TimeSpan.FromMilliseconds(Row.PlayDurationMs));
    public string SourceId => RemoteTrack.ParseUri(Row.Path)?.Service ?? "local";
    public string SourceBadge => SourceBadgeHelper.Label(SourceId);
    public IBrush SourceBrush => SourceBadgeHelper.Brush(SourceId);

    [ObservableProperty] private bool _isSelected = isSelected;
    public string CheckGlyph => IsSelected ? "\uE73E" : "\uE710";
    partial void OnIsSelectedChanged(bool value) => OnPropertyChanged(nameof(CheckGlyph));
}

public enum QuickAccessKind { Playlist, YouTubeTrack, LocalFolder }

public enum FavoriteKind { Playlist, Album, Artist, Track }

public static class SourceBadgeHelper
{
    public static string Label(string sourceId) => sourceId switch
    {
        "universal" => Loc.T("Universal"),
        "spotify" => "Spotify",
        "tidal" => "TIDAL",
        "yt" => "YouTube",
        _ => Loc.T("Local"),
    };

    public static IBrush Brush(string sourceId) => SolidColorBrush.Parse(sourceId switch
    {
        "universal" => "#45B39D",
        "spotify" => "#1ED760",
        "tidal" => "#6EB5D8",
        "yt" => "#FF5A52",
        _ => "#D8A24E",
    });

    public static bool Matches(string sourceId, HomeSource filter) => filter switch
    {
        HomeSource.All => true,
        HomeSource.Local => sourceId == "local",
        HomeSource.Spotify => sourceId == "spotify",
        HomeSource.Tidal => sourceId == "tidal",
        HomeSource.YouTube => sourceId == "yt",
        _ => true,
    };
}

public sealed record FavoritePlaylistEntry(
    string Service,
    string Id,
    string Name,
    int Count,
    string? Extra = null,
    string? CoverUrl = null);

public sealed record FavoriteItemEntry(
    FavoriteKind Kind,
    string Service,
    string Id,
    string Name,
    int Count = 0,
    string? Extra = null,
    string? CoverUrl = null,
    RemoteTrack? Track = null)
{
    public string Key => KeyOf(Kind, Service, Id);
    public static string KeyOf(FavoriteKind kind, string service, string id) => $"{kind}:{service}:{id}";
}

public sealed record QuickAccessSnapshot(
    string Source,
    QuickAccessKind Kind,
    string TargetId,
    string Title,
    string Subtitle,
    string? CoverUrl = null,
    RemoteTrack? Track = null,
    long? FolderId = null,
    long UpdatedAt = 0);

public sealed partial class QuickAccessItem : ObservableObject
{
    private Bitmap? _thumb;
    private bool _thumbRequested;

    public QuickAccessItem(QuickAccessSnapshot snapshot) => Snapshot = snapshot;

    public QuickAccessSnapshot Snapshot { get; }
    public string Source => Snapshot.Source;
    public QuickAccessKind Kind => Snapshot.Kind;
    public string Title => Snapshot.Title;
    public string Subtitle => Snapshot.Subtitle;
    public string SourceBadge => SourceBadgeHelper.Label(Source);
    public IBrush SourceBrush => SourceBadgeHelper.Brush(Source);
    public string FallbackGlyph => Kind switch
    {
        QuickAccessKind.LocalFolder => "\uE8B7",
        QuickAccessKind.YouTubeTrack => "\uE8D6",
        _ => "\uE8FD",
    };

    public Bitmap? Thumb
    {
        get
        {
            if (!_thumbRequested) { _thumbRequested = true; _ = LoadThumbAsync(); }
            return _thumb;
        }
    }

    private async Task LoadThumbAsync()
    {
        if (Snapshot.Track is { } rt)
        {
            if (!string.IsNullOrWhiteSpace(rt.CoverUrl))
                _thumb = await CoverCache.GetUrlAsync(rt.CoverUrl);
            if (_thumb is null)
                _thumb = await CoverCache.GetAsync(new TrackRow(0, rt.Uri, rt.Title, rt.Artist, rt.Album, null, null, null, null, null, rt.DurationMs, rt.Service, 0, null, 2, null, 0, null, 0, 0, 0, null, null, null, null, null));
        }
        else if (!string.IsNullOrWhiteSpace(Snapshot.CoverUrl))
        {
            if (Snapshot.CoverUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                _thumb = await CoverCache.GetUrlAsync(Snapshot.CoverUrl);
            else
                _thumb = await CoverCache.GetAsync(new TrackRow(1, Snapshot.CoverUrl, Title, null, null, null, null, null, null, null, 0, "", 0, null, 2, null, 0, null, 0, 0, Snapshot.FolderId ?? 0, null, null, null, null, null));
        }
        OnPropertyChanged(nameof(Thumb));
    }
}

public sealed partial class GroupListItem : ObservableObject
{
    public GroupListItem(
        GroupRow row,
        string sourceId = "local",
        bool showSourceBadge = false,
        FavoriteKind? favoriteKind = null,
        bool isFavorite = false,
        string? itemId = null,
        string? coverUrl = null,
        RemoteAlbum? remoteAlbum = null,
        RemoteArtist? remoteArtist = null,
        RemotePlaylist? remotePlaylist = null,
        RemoteList? remoteList = null)
    {
        Row = row;
        SourceId = sourceId;
        ShowSourceBadge = showSourceBadge;
        FavoriteKind = favoriteKind;
        _isFavorite = isFavorite;
        ItemId = itemId ?? row.Id.ToString();
        CoverUrl = coverUrl;
        RemoteAlbum = remoteAlbum;
        RemoteArtist = remoteArtist;
        RemotePlaylist = remotePlaylist;
        RemoteList = remoteList;
    }

    public GroupRow Row { get; }
    public string Name => Row.Name;
    public string? Extra => Row.Extra;
    public int Count => Row.Count;
    public bool ShowCount => Row.Count > 0;
    public string SourceId { get; }
    public string SourceBadge => SourceBadgeHelper.Label(SourceId);
    public IBrush SourceBrush => SourceBadgeHelper.Brush(SourceId);
    public bool ShowSourceBadge { get; }
    public FavoriteKind? FavoriteKind { get; }
    public bool CanFavorite => FavoriteKind is not null;
    public bool IsPlaylist => FavoriteKind == PowerBay.App.FavoriteKind.Playlist;
    public string ItemId { get; }
    public string? CoverUrl { get; }
    public RemoteAlbum? RemoteAlbum { get; }
    public RemoteArtist? RemoteArtist { get; }
    public RemotePlaylist? RemotePlaylist { get; }
    public RemoteList? RemoteList { get; }

    [ObservableProperty] private bool _isFavorite;
    public string FavoriteGlyph => IsFavorite ? "\uEB52" : "\uEB51";
    public IBrush FavoriteBrush => SolidColorBrush.Parse(IsFavorite ? "#E0707A" : "#707070");
    public string FavoriteTip => IsFavorite ? Loc.T("Quitar de Favoritas") : Loc.T("Guardar en Favoritas");
    partial void OnIsFavoriteChanged(bool value)
    {
        OnPropertyChanged(nameof(FavoriteGlyph));
        OnPropertyChanged(nameof(FavoriteBrush));
        OnPropertyChanged(nameof(FavoriteTip));
    }

    public FavoriteItemEntry? ToFavoriteEntry() =>
        FavoriteKind is { } k ? new FavoriteItemEntry(k, SourceId, ItemId, Name, Count, Extra, CoverUrl) : null;
}

internal static class HomePersistence
{
    private const string LegacyFavoritesKey = "playlists.favorites.v1";
    private const string FavoritesKey = "library.favorites.v2";
    private const string QuickAccessKey = "home.quickaccess.v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static List<FavoriteItemEntry> LoadFavorites(SettingsStore s)
    {
        if (Deserialize<List<FavoriteItemEntry>>(s.Get(FavoritesKey)) is { Count: > 0 } v2)
            return v2;
        var legacy = Deserialize<List<FavoritePlaylistEntry>>(s.Get(LegacyFavoritesKey));
        if (legacy is null or { Count: 0 }) return [];
        return legacy.Select(p => new FavoriteItemEntry(FavoriteKind.Playlist, p.Service, p.Id, p.Name, p.Count, p.Extra, p.CoverUrl)).ToList();
    }

    public static void SaveFavorites(SettingsStore s, IEnumerable<FavoriteItemEntry> items) =>
        s.Set(FavoritesKey, JsonSerializer.Serialize(items.ToList(), Json));

    public static Dictionary<string, QuickAccessSnapshot> LoadQuickAccess(SettingsStore s) =>
        Deserialize<Dictionary<string, QuickAccessSnapshot>>(s.Get(QuickAccessKey)) ?? [];

    public static void SaveQuickAccess(SettingsStore s, Dictionary<string, QuickAccessSnapshot> map) =>
        s.Set(QuickAccessKey, JsonSerializer.Serialize(map, Json));

    private static T? Deserialize<T>(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return default;
        try { return JsonSerializer.Deserialize<T>(raw, Json); }
        catch { return default; }
    }
}
