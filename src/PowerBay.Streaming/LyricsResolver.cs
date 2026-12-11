using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PowerBay.Streaming;

/// <summary>Cliente de LRCLIB (lrclib.net) para obtener letras sincronizadas LRC o planas como respaldo.</summary>
public sealed class LrcLibClient(HttpClient http)
{
    private const string UserAgent = "PowerBay/0.3 (https://github.com/matiasdante/powerbay)";

    public async Task<RemoteLyrics?> FetchAsync(string title, string artist, string? album, long durationMs, CancellationToken ct = default)
    {
        var cleanTitle = StreamMatcher.CoreTitle(title);
        if (string.IsNullOrWhiteSpace(cleanTitle)) cleanTitle = title.Trim();
        var cleanArtist = artist.Split(',', 2)[0].Trim();
        if (string.IsNullOrWhiteSpace(cleanTitle) || string.IsNullOrWhiteSpace(cleanArtist)) return null;

        var sec = durationMs > 0 ? (long)Math.Round(durationMs / 1000.0) : 0;
        var exactUrl = $"https://lrclib.net/api/get?artist_name={Uri.EscapeDataString(cleanArtist)}&track_name={Uri.EscapeDataString(cleanTitle)}"
            + (string.IsNullOrWhiteSpace(album) ? "" : $"&album_name={Uri.EscapeDataString(album.Trim())}")
            + (sec > 0 ? $"&duration={sec}" : "");

        var exact = await TryGetOneAsync(exactUrl, ct);
        if (!string.IsNullOrWhiteSpace(exact?.SyncedLrc))
            return exact;

        var searchUrl = $"https://lrclib.net/api/search?track_name={Uri.EscapeDataString(cleanTitle)}&artist_name={Uri.EscapeDataString(cleanArtist)}";
        if (await TrySearchBestAsync(searchUrl, sec, ct) is { } best)
        {
            if (!string.IsNullOrWhiteSpace(best.SyncedLrc) || exact is null) return best;
        }
        return exact;
    }

    private async Task<RemoteLyrics?> TryGetOneAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode == HttpStatusCode.NotFound || !res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            return ParseRecord(doc.RootElement);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    private async Task<RemoteLyrics?> TrySearchBestAsync(string url, long durationSec, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            using var res = await http.SendAsync(req, ct);
            if (!res.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

            RemoteLyrics? plainCandidate = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (durationSec > 0 && item.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number)
                {
                    if (Math.Abs(d.GetDouble() - durationSec) > 15) continue;
                }
                if (ParseRecord(item) is not { } rec) continue;
                if (!string.IsNullOrWhiteSpace(rec.SyncedLrc)) return rec;
                plainCandidate ??= rec;
            }
            return plainCandidate;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    public static RemoteLyrics? ParseRecord(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var synced = SidecarApiClient.Str(e, "syncedLyrics");
        var plain = SidecarApiClient.Str(e, "plainLyrics");
        if (string.IsNullOrWhiteSpace(synced) && string.IsNullOrWhiteSpace(plain))
        {
            if (e.TryGetProperty("instrumental", out var inst) && inst.ValueKind == JsonValueKind.True)
                return new RemoteLyrics(null, "Instrumental", "LRCLIB");
            return null;
        }
        return new RemoteLyrics(
            string.IsNullOrWhiteSpace(synced) ? null : synced,
            string.IsNullOrWhiteSpace(plain) ? null : plain,
            "LRCLIB");
    }
}

/// <summary>
/// Resuelve letras en cascada priorizando siempre letras sincronizadas (LRC):
/// Local (.lrc / tag) → servicio oficial (Spotify/TIDAL) → LRCLIB sincronizada → plano del servicio → plano de LRCLIB.
/// </summary>
public sealed class LyricsResolver
{
    private readonly LrcLibClient _lrcLib;
    private readonly Func<string, IMusicService?>? _serviceOf;
    private readonly Func<string, (string? SyncedLrc, string? Plain)>? _localLoader;
    private readonly string? _cacheDir;

    public LyricsResolver(
        LrcLibClient lrcLib,
        Func<string, IMusicService?>? serviceOf = null,
        Func<string, (string? SyncedLrc, string? Plain)>? localLoader = null,
        string? cacheDir = null)
    {
        _lrcLib = lrcLib;
        _serviceOf = serviceOf;
        _localLoader = localLoader;
        _cacheDir = cacheDir;
    }

    public async Task<RemoteLyrics?> ResolveAsync(
        string path,
        string title,
        string artist,
        string? album,
        long durationMs,
        CancellationToken ct = default)
    {
        var parsed = RemoteTrack.ParseUri(path);
        if (parsed is null)
        {
            var local = _localLoader?.Invoke(path) ?? (null, null);
            if (!string.IsNullOrWhiteSpace(local.SyncedLrc))
                return new RemoteLyrics(local.SyncedLrc, null, "Archivo local");

            var remote = await ResolveLrcLibCachedAsync(title, artist, album, durationMs, ct);
            if (!string.IsNullOrWhiteSpace(remote?.SyncedLrc)) return remote;
            if (!string.IsNullOrWhiteSpace(local.Plain))
                return new RemoteLyrics(null, local.Plain, "Archivo local");
            return remote;
        }

        var (svcId, trackId) = parsed.Value;
        var cacheKey = $"{svcId}:{trackId}";
        if (TryReadCache(cacheKey) is { } hit) return hit;

        RemoteLyrics? serviceLyrics = null;
        if (_serviceOf?.Invoke(svcId) is { SignedIn: true } svc)
        {
            try { serviceLyrics = await svc.LyricsAsync(trackId, ct); }
            catch (OperationCanceledException) { throw; }
            catch { /* si falla la API del servicio, se intenta LRCLIB */ }
        }

        if (!string.IsNullOrWhiteSpace(serviceLyrics?.SyncedLrc))
        {
            WriteCache(cacheKey, serviceLyrics);
            return serviceLyrics;
        }

        var lrc = await ResolveLrcLibCachedAsync(title, artist, album, durationMs, ct);
        if (!string.IsNullOrWhiteSpace(lrc?.SyncedLrc))
        {
            WriteCache(cacheKey, lrc);
            return lrc;
        }

        var fallback = !string.IsNullOrWhiteSpace(serviceLyrics?.Plain) ? serviceLyrics : lrc;
        if (fallback is not null) WriteCache(cacheKey, fallback);
        return fallback;
    }

    private async Task<RemoteLyrics?> ResolveLrcLibCachedAsync(string title, string artist, string? album, long durationMs, CancellationToken ct)
    {
        var sec = durationMs > 0 ? (long)Math.Round(durationMs / 1000.0) : 0;
        var key = $"lrclib:{artist.Trim().ToLowerInvariant()}|{title.Trim().ToLowerInvariant()}|{sec}";
        if (TryReadCache(key) is { } cached) return cached;
        var fetched = await _lrcLib.FetchAsync(title, artist, album, durationMs, ct);
        if (fetched is not null) WriteCache(key, fetched);
        return fetched;
    }

    private string? CachePath(string key)
    {
        if (string.IsNullOrWhiteSpace(_cacheDir)) return null;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();
        return Path.Combine(_cacheDir, hash + ".json");
    }

    private RemoteLyrics? TryReadCache(string key)
    {
        if (CachePath(key) is not { } file || !File.Exists(file)) return null;
        try
        {
            if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) > TimeSpan.FromDays(14)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var r = doc.RootElement;
            return new RemoteLyrics(
                SidecarApiClient.Str(r, "syncedLrc"),
                SidecarApiClient.Str(r, "plain"),
                SidecarApiClient.Str(r, "source"));
        }
        catch { return null; }
    }

    private void WriteCache(string key, RemoteLyrics lrc)
    {
        if (CachePath(key) is not { } file) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var json = JsonSerializer.Serialize(new { syncedLrc = lrc.SyncedLrc, plain = lrc.Plain, source = lrc.Source });
            File.WriteAllText(file, json);
        }
        catch { /* caché opcional */ }
    }
}

/// <summary>Formato legible de calidad y origen de reproducción para el reproductor.</summary>
public static class StreamFormat
{
    public static string ServiceLabel(string? service) => service switch
    {
        "spotify" => "Spotify",
        "tidal" => "TIDAL",
        "yt" => "YouTube",
        "spotify:yt" => "Spotify (YouTube)",
        "tidal:yt" => "TIDAL (YouTube)",
        _ => service ?? "",
    };

    public static string DescribeRemote(string service, ResolvedStream? stream)
    {
        if (stream is null)
            return $"{ServiceLabel(service)} · Conectando…";

        var label = ServiceLabel(stream.Provider ?? service);
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(label)) parts.Add(label);
        if (stream.SampleRate is > 0) parts.Add($"{stream.SampleRate.Value / 1000.0:0.#} kHz");
        if (stream.BitDepth is > 0) parts.Add($"{stream.BitDepth}-bit");
        if (stream.BitrateKbps is > 0 && !(stream.BitDepth is > 0 && string.Equals(stream.Codec, "flac", StringComparison.OrdinalIgnoreCase)))
            parts.Add($"{Math.Round(stream.BitrateKbps.Value)} kbps");
        if (!string.IsNullOrWhiteSpace(stream.Codec)) parts.Add(stream.Codec.ToUpperInvariant());
        return string.Join(" · ", parts);
    }
}
