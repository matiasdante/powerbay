using System.Text.Json;

namespace PowerBay.Streaming;

/// <summary>Cuenta de YouTube / YouTube Music autenticada vía cookies del navegador o cookies.txt usando yt-dlp.</summary>
public sealed class YouTubeApi(Func<string?> ytdlpPath) : IMusicService
{
    private string? _browser;
    private string? _cookiesFile;
    private string _user = "";

    public string Name => "YouTube";
    public string Id => "yt";
    public bool SignedIn => !string.IsNullOrWhiteSpace(_browser) || !string.IsNullOrWhiteSpace(_cookiesFile);
    public string? CookiesBrowser => _browser;
    public string? CookiesFile => _cookiesFile;

    public event Action<string?>? SessionChanged;

    private YtDlp Tool => new(YtDlp.Find(ytdlpPath()) ?? throw new YtDlpException(
        "No encontré yt-dlp. Ponelo en la carpeta «tools» junto a PowerBay.exe."));

    public async Task<string> SignInAsync(string? browser, string? cookiesFile, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(browser) && string.IsNullOrWhiteSpace(cookiesFile))
            throw new ServiceException("Elegí un navegador con sesión abierta o indicá un archivo cookies.txt.");
        if (!string.IsNullOrWhiteSpace(cookiesFile) && !File.Exists(cookiesFile))
            throw new ServiceException("No encontré el archivo cookies.txt indicado.");

        var (label, _) = await Tool.UserPlaylistsAsync(browser, cookiesFile, ct);
        _browser = string.IsNullOrWhiteSpace(cookiesFile) ? browser : null;
        _cookiesFile = string.IsNullOrWhiteSpace(cookiesFile) ? null : cookiesFile;
        _user = label;
        SessionChanged?.Invoke(JsonSerializer.Serialize(new { browser = _browser, cookiesFile = _cookiesFile, user = _user }));
        return _user;
    }

    public async Task<string> RestoreAsync(string sessionJson, CancellationToken ct = default)
    {
        using var doc = JsonDocument.Parse(sessionJson);
        var root = doc.RootElement;
        var browser = root.TryGetProperty("browser", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null;
        var file = root.TryGetProperty("cookiesFile", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null;
        return await SignInAsync(browser, file, ct);
    }

    public Task SignOutAsync(CancellationToken ct = default)
    {
        _browser = null;
        _cookiesFile = null;
        _user = "";
        SessionChanged?.Invoke(null);
        return Task.CompletedTask;
    }

    public async Task<SearchResults> SearchAsync(string query, SearchFilter filter = SearchFilter.Tracks, CancellationToken ct = default)
    {
        if (filter != SearchFilter.Tracks) return SearchResults.Empty;
        var tool = Tool;
        tool.CookiesBrowser = _browser;
        tool.CookiesFile = _cookiesFile;
        var found = await tool.SearchAsync(query, 15, ct);
        var tracks = found
            .Where(c => c.DurationMs > 0)
            .Select(c => new RemoteTrack("yt", c.Id, c.Title, c.Channel.Replace(" - Topic", "", StringComparison.OrdinalIgnoreCase), null, c.DurationMs, null, $"https://i.ytimg.com/vi/{c.Id}/hqdefault.jpg"))
            .ToList();
        return new SearchResults(tracks, [], [], []);
    }

    public async Task<IReadOnlyList<RemoteList>> ListsAsync(CancellationToken ct = default)
    {
        if (!SignedIn) return [];
        var (_, lists) = await Tool.UserPlaylistsAsync(_browser, _cookiesFile, ct);
        return lists;
    }

    public async Task<IReadOnlyList<RemoteTrack>> ListTracksAsync(string listId, CancellationToken ct = default) =>
        (await ListTracksPageAsync(listId, 0, 50, ct)).Tracks;

    public Task<TrackPage> ListTracksPageAsync(string listId, int offset = 0, int limit = 50, CancellationToken ct = default)
    {
        if (!SignedIn) throw new ServiceException("Conectá tu cuenta de YouTube en Menú ▸ Cuentas.");
        return Tool.PlaylistTracksPageAsync(listId, offset, limit, _browser, _cookiesFile, ct);
    }
}
