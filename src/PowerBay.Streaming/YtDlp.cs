using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace PowerBay.Streaming;

/// <summary>Ejecuta un proceso y devuelve su salida. Se separa para poder probar sin yt-dlp.</summary>
public interface IProcessRunner
{
    Task<(int ExitCode, string Stdout, string Stderr)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct);
}

public sealed class ProcessRunner : IProcessRunner
{
    // Windows suelta un .exe recién escrito (instalador, antivirus que lo escanea) con 2 = no está todavía, 5 = acceso denegado,
    // 32 = en uso o 225 = bloqueado por el antivirus. Pasa solo en los primeros segundos: se reintenta en vez de fallar la pista.
    private static readonly int[] Transient = [2, 5, 32, 225];
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)];

    public async Task<(int, string, string)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { return await RunOnceAsync(exe, args, ct); }
            catch (System.ComponentModel.Win32Exception ex) when (attempt < Backoff.Length && Array.IndexOf(Transient, ex.NativeErrorCode) >= 0)
            { await Task.Delay(Backoff[attempt], ct); }
        }
    }

    private static async Task<(int, string, string)> RunOnceAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            // La carpeta de trabajo no se hereda: una app lanzada por el instalador hereda la suya (una carpeta temporal que se borra)
            // y CreateProcess falla con "el nombre del directorio no es válido". La del propio ejecutable siempre existe.
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(exe)) ?? "",
        };
        foreach (var a in args) psi.ArgumentList.Add(a);   // sin shell: lo que viene de las APIs no puede inyectar opciones
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo iniciar " + exe);
        var so = p.StandardOutput.ReadToEndAsync(ct);
        var se = p.StandardError.ReadToEndAsync(ct);
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { /* ya terminó */ } throw; }
        return (p.ExitCode, await so, await se);
    }
}

public sealed class YtDlpException(string message) : Exception(message);

/// <summary>Envoltorio de yt-dlp: busca candidatos y resuelve la URL directa del mejor audio. No descarga nada.</summary>
public sealed class YtDlp(string exePath, IProcessRunner? runner = null)
{
    private readonly IProcessRunner _run = runner ?? new ProcessRunner();
    public string ExePath => exePath;
    public string? CookiesBrowser { get; set; }
    public string? CookiesFile { get; set; }

    /// <summary>Busca yt-dlp en: la ruta pedida, junto a la app (tools\yt-dlp.exe o yt-dlp.exe) y el PATH.</summary>
    public static string? Find(string? configured = null)
    {
        var names = OperatingSystem.IsWindows() ? new[] { "yt-dlp.exe" } : new[] { "yt-dlp" };
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        foreach (var n in names)
            foreach (var dir in new[] { Path.Combine(AppContext.BaseDirectory, "tools"), AppContext.BaseDirectory })
                if (File.Exists(Path.Combine(dir, n))) return Path.Combine(dir, n);
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var n in names)
                try { var f = Path.Combine(dir.Trim('"'), n); if (File.Exists(f)) return f; } catch { /* PATH con basura */ }
        return null;
    }

    private static readonly string[] Common = ["--no-warnings", "--no-config", "--ignore-config", "--no-cache-dir"];

    private IEnumerable<string> CookieArgs(string? browserOverride = null, string? fileOverride = null)
    {
        var file = fileOverride ?? CookiesFile;
        if (!string.IsNullOrWhiteSpace(file) && File.Exists(file)) return ["--cookies", file];
        var browser = browserOverride ?? CookiesBrowser;
        if (!string.IsNullOrWhiteSpace(browser)) return ["--cookies-from-browser", browser.ToLowerInvariant()];
        return [];
    }

    public async Task<IReadOnlyList<Candidate>> SearchAsync(string query, int count, CancellationToken ct)
    {
        var args = new List<string>(Common);
        args.AddRange(CookieArgs());
        args.AddRange(["--flat-playlist", "-J", $"ytsearch{Math.Clamp(count, 1, 20)}:{query}"]);   // el prefijo impide que 'query' se lea como opción
        var (code, so, se) = await _run.RunAsync(exePath, args, ct);
        if (code != 0) throw new YtDlpException(Short(se, "la búsqueda falló"));
        return ParseSearch(so);
    }

    public async Task<ResolvedStream> ResolveAsync(string videoIdOrUrl, CancellationToken ct)
    {
        var url = videoIdOrUrl.Contains("://") ? videoIdOrUrl : "https://www.youtube.com/watch?v=" + videoIdOrUrl;
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) throw new YtDlpException("URL no válida");
        var args = new List<string>(Common);
        args.AddRange(CookieArgs());
        args.AddRange(["--no-playlist", "-J", "-f", "bestaudio/best", "--", url]);
        var (code, so, se) = await _run.RunAsync(exePath, args, ct);
        if (code != 0) throw new YtDlpException(Short(se, "no se pudo resolver el audio"));
        return ParseResolved(so);
    }

    public async Task<(string Label, IReadOnlyList<RemoteList> Lists)> UserPlaylistsAsync(string? browser, string? cookiesFile, CancellationToken ct)
    {
        var args = new List<string>(Common);
        args.AddRange(CookieArgs(browser, cookiesFile));
        args.AddRange(["--flat-playlist", "-J", "https://www.youtube.com/feed/playlists"]);
        var (code, so, se) = await _run.RunAsync(exePath, args, ct);
        if (code != 0) throw new YtDlpException(Short(se, "no se pudieron leer las listas de YouTube"));

        var lists = new List<RemoteList>
        {
            new("LM", "Música que te gusta", 0),
            new("LL", "Videos que me gustan", 0),
        };
        string? owner = null;
        using var doc = JsonDocument.Parse(so);
        var root = doc.RootElement;
        owner = Str(root, "uploader") ?? Str(root, "channel");
        if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in entries.EnumerateArray())
            {
                var id = Str(e, "id");
                var title = Str(e, "title");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;
                if (id is "LM" or "LL" or "WL") continue;
                var count = e.TryGetProperty("playlist_count", out var pc) && pc.TryGetInt32(out var n) ? n : 0;
                lists.Add(new RemoteList(id, title, count, ThumbOf(e)));
            }
        }
        var label = !string.IsNullOrWhiteSpace(owner) ? owner
            : !string.IsNullOrWhiteSpace(cookiesFile) ? "cookies.txt"
            : browser ?? "YouTube";
        return (label, lists);
    }

    public async Task<TrackPage> PlaylistTracksPageAsync(string listId, int offset, int limit, string? browser, string? cookiesFile, CancellationToken ct)
    {
        var lim = Math.Clamp(limit, 1, 50);
        var off = Math.Max(0, offset);
        var url = listId switch
        {
            "LM" => "https://music.youtube.com/playlist?list=LM",
            "LL" => "https://www.youtube.com/playlist?list=LL",
            _ when listId.Contains("://") => listId,
            _ => $"https://www.youtube.com/playlist?list={Uri.EscapeDataString(listId)}",
        };
        var args = new List<string>(Common);
        args.AddRange(CookieArgs(browser, cookiesFile));
        args.AddRange(["--flat-playlist", "--playlist-items", $"{off + 1}:{off + lim}", "-J", url]);
        var (code, so, se) = await _run.RunAsync(exePath, args, ct);
        if (code != 0) throw new YtDlpException(Short(se, "no se pudo leer la lista de YouTube"));

        using var doc = JsonDocument.Parse(so);
        var root = doc.RootElement;
        var total = root.TryGetProperty("playlist_count", out var pc) && pc.TryGetInt32(out var tc) ? tc : 0;
        var tracks = new List<RemoteTrack>();
        if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in entries.EnumerateArray())
            {
                var id = Str(e, "id");
                var title = Str(e, "title");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(title)) continue;
                var ch = (Str(e, "channel") ?? Str(e, "uploader") ?? "YouTube").Replace(" - Topic", "", StringComparison.OrdinalIgnoreCase);
                var ms = e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? (long)(d.GetDouble() * 1000) : 0;
                tracks.Add(new RemoteTrack("yt", id, title, ch, null, ms, null, ThumbOf(e) ?? $"https://i.ytimg.com/vi/{id}/hqdefault.jpg"));
            }
        }
        var effectiveTotal = Math.Max(total, off + tracks.Count);
        var hasMore = total > 0 ? (off + tracks.Count) < total : tracks.Count == lim;
        return new TrackPage(tracks, effectiveTotal, off, lim, hasMore);
    }

    private static string? ThumbOf(JsonElement e)
    {
        if (e.TryGetProperty("thumbnails", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            string? last = null;
            foreach (var t in arr.EnumerateArray())
                if (Str(t, "url") is { } u) last = u;
            if (last is not null) return last;
        }
        return Str(e, "thumbnail");
    }

    public async Task<string> VersionAsync(CancellationToken ct)
    {
        var (code, so, se) = await _run.RunAsync(exePath, ["--version"], ct);
        return code == 0 ? so.Trim() : throw new YtDlpException(Short(se, "yt-dlp no responde"));
    }

    public static IReadOnlyList<Candidate> ParseSearch(string json)
    {
        var res = new List<Candidate>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("entries", out var entries)) return res;
        foreach (var e in entries.EnumerateArray())
        {
            var id = Str(e, "id");
            if (id is null) continue;
            var ch = Str(e, "channel") ?? Str(e, "uploader") ?? "";
            var ms = e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? (long)(d.GetDouble() * 1000) : 0;
            res.Add(new Candidate(id, Str(e, "title") ?? "", ch, ms, Str(e, "url") ?? "https://www.youtube.com/watch?v=" + id));
        }
        return res;
    }

    public static ResolvedStream ParseResolved(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var el = r;
        if (!r.TryGetProperty("url", out _) && r.TryGetProperty("requested_formats", out var rf) && rf.GetArrayLength() > 0) el = rf[0];
        var url = Str(el, "url") ?? throw new YtDlpException("yt-dlp no devolvió una URL");
        var sb = new StringBuilder();
        if (el.TryGetProperty("http_headers", out var h) && h.ValueKind == JsonValueKind.Object)
            foreach (var p in h.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String && IsSafeHeader(p.Name, p.Value.GetString()!)) sb.Append(p.Name).Append(": ").Append(p.Value.GetString()).Append('\n');
        double? abr = el.TryGetProperty("abr", out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDouble() : null;
        return new ResolvedStream(url, sb.ToString(), ExpiryOf(url), Str(el, "acodec"), abr, Str(r, "id") ?? "");
    }

    /// <summary>googlevideo.com y otros llevan "expire=UNIX" en la query.</summary>
    public static DateTimeOffset? ExpiryOf(string url)
    {
        var q = url.IndexOf('?');
        if (q < 0) return null;
        foreach (var kv in url[(q + 1)..].Split('&'))
            if (kv.StartsWith("expire=", StringComparison.Ordinal) && long.TryParse(kv.AsSpan(7), out var t)) return DateTimeOffset.FromUnixTimeSeconds(t);
        return null;
    }

    private static bool IsSafeHeader(string name, string value) =>
        name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && !value.Contains('\r') && !value.Contains('\n');

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Short(string stderr, string fallback)
    {
        var line = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase)) ?? stderr.Trim();
        return line.Length == 0 ? fallback : line.Length > 300 ? line[..300] : line;
    }
}
