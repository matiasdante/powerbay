using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace PowerBay.Streaming;

/// <summary>Última versión publicada: etiqueta, página del release (con sus notas) e instalador si lo trae.</summary>
public sealed record ReleaseInfo(string Tag, string PageUrl, string? InstallerName, string? InstallerUrl, string? SumsUrl);

/// <summary>
/// Pregunta a GitHub por <c>releases/latest</c> y compara con la versión instalada. Nunca lanza por red caída, límite de la API o
/// respuestas raras: devuelve <c>null</c> y la app sigue como si no hubiera nada nuevo.
/// </summary>
public sealed class UpdateChecker(HttpClient http, string repo = "matiasdante/powerbay")
{
    public string Repo => repo;

    public async Task<ReleaseInfo?> LatestAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repo}/releases/latest");
            req.Headers.UserAgent.ParseAdd("PowerBay-update-check");   // GitHub rechaza pedidos sin User-Agent
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await http.SendAsync(req, ct);
            if (res.StatusCode != HttpStatusCode.OK) return null;      // 403/429 = límite de la API, 404 = sin releases
            return Parse(await res.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>Lee la respuesta de la API; ignora borradores y prerreleases.</summary>
    public static ReleaseInfo? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.ValueKind != JsonValueKind.Object || Flag(r, "draft") || Flag(r, "prerelease")) return null;
        var tag = Str(r, "tag_name");
        var page = GitHubUrl(Str(r, "html_url"));
        if (tag is null || page is null || !TryParseVersion(tag, out _)) return null;
        string? name = null, url = null, sums = null;
        if (r.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (var a in assets.EnumerateArray())
            {
                var n = Str(a, "name"); var u = GitHubUrl(Str(a, "browser_download_url"));
                if (n is null || u is null) continue;
                if (n.StartsWith("PowerBay-", StringComparison.Ordinal) && n.EndsWith("-x64-setup.exe", StringComparison.Ordinal)) { name = n; url = u; }
                else if (n == "SHA256SUMS.txt") sums = u;
            }
        return new ReleaseInfo(tag, page, name, url, sums);
    }

    /// <summary>"v0.2.1", "0.2.1+abc123" y "0.3.0-beta.1" (la parte de prerelease se separa aparte).</summary>
    public static bool TryParseVersion(string? s, out Version version, out bool prerelease)
    {
        version = new Version(0, 0); prerelease = false;
        if (string.IsNullOrWhiteSpace(s)) return false;
        s = s.Trim().TrimStart('v', 'V');
        var plus = s.IndexOf('+'); if (plus >= 0) s = s[..plus];
        var dash = s.IndexOf('-'); if (dash >= 0) { prerelease = true; s = s[..dash]; }
        var parts = s.Split('.');
        if (parts.Length is < 1 or > 4 || parts.Any(p => !uint.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _))) return false;
        version = new Version(int.Parse(parts[0], CultureInfo.InvariantCulture), parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : 0,
            parts.Length > 2 ? int.Parse(parts[2], CultureInfo.InvariantCulture) : 0);
        if (parts.Length > 3) version = new Version(version.Major, version.Minor, version.Build, int.Parse(parts[3], CultureInfo.InvariantCulture));
        return true;
    }

    public static bool TryParseVersion(string? s, out Version version) => TryParseVersion(s, out version, out _);

    /// <summary>¿<paramref name="latest"/> es posterior a <paramref name="current"/>? Una versión final le gana a su propio prerelease (0.3.0 &gt; 0.3.0-beta).</summary>
    public static bool IsNewer(string? latest, string? current)
    {
        if (!TryParseVersion(latest, out var l, out var lp) || !TryParseVersion(current, out var c, out var cp)) return false;
        var cmp = l.CompareTo(c);
        return cmp > 0 || (cmp == 0 && cp && !lp);
    }

    /// <summary>
    /// Baja el instalador a <paramref name="dir"/> y comprueba su SHA-256 contra <c>SHA256SUMS.txt</c> del mismo release.
    /// Devuelve la ruta, o <c>null</c> si falta algo o la suma no coincide (el archivo se borra): quien llama abre la página del release.
    /// </summary>
    public async Task<string?> DownloadInstallerAsync(ReleaseInfo rel, string dir, CancellationToken ct = default)
    {
        if (rel.InstallerUrl is null || rel.InstallerName is null || rel.SumsUrl is null) return null;
        var path = Path.Combine(dir, Path.GetFileName(rel.InstallerName));   // el nombre viene de la red: solo el último tramo
        try
        {
            var expected = SumFor(await http.GetStringAsync(rel.SumsUrl, ct), rel.InstallerName);
            if (expected is null) return null;
            Directory.CreateDirectory(dir);
            await using (var src = await http.GetStreamAsync(rel.InstallerUrl, ct))
            await using (var dst = File.Create(path))
                await src.CopyToAsync(dst, ct);
            await using var f = File.OpenRead(path);
            if (Convert.ToHexString(await SHA256.HashDataAsync(f, ct)).Equals(expected, StringComparison.OrdinalIgnoreCase)) return path;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or TaskCanceledException) { }
        try { File.Delete(path); } catch { /* en uso o ya no está */ }
        return null;
    }

    /// <summary>Hash de <paramref name="file"/> en un SHA256SUMS ("hash  nombre" o "hash *nombre").</summary>
    public static string? SumFor(string sums, string file)
    {
        foreach (var line in sums.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var i = line.IndexOf(' ');
            if (i == 64 && line[(i + 1)..].TrimStart(' ', '*') == file && line[..64].All(Uri.IsHexDigit)) return line[..64];
        }
        return null;
    }

    /// <summary>Lo que viene de la red solo se abre o descarga si es https en github.com.</summary>
    public static string? GitHubUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host == "github.com" ? u.AbsoluteUri : null;

    private static bool Flag(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
