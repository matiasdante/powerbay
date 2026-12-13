using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using PowerBay.Streaming;

namespace PowerBay.Streaming.Tests;

public class OAuthTests
{
    [Fact]
    public void PkceChallengeMatchesRfc7636Example() =>
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM", OAuth.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));

    [Fact]
    public void ParsesTokensKeepingTheOldRefreshWhenNoneIsReturned()
    {
        var t = OAuth.ParseTokens("""{"access_token":"a","expires_in":3600}""", "old");
        Assert.Equal("old", t.Refresh); Assert.True(t.Fresh);
        Assert.Equal("new", OAuth.ParseTokens("""{"access_token":"a","refresh_token":"new"}""", "old").Refresh);
    }

    [Theory]
    [InlineData("""{"error":"invalid_client","error_description":"Invalid client secret"}""", "Invalid client secret")]
    [InlineData("""{"error":{"status":401,"message":"The access token expired"}}""", "The access token expired")]
    [InlineData("""{"errors":[{"status":"400","detail":"countryCode is required"}]}""", "countryCode is required")]
    [InlineData("<html>", "HTTP 502")]
    public void ErrorTextUnderstandsEachApiShape(string json, string expected) => Assert.Equal(expected, OAuth.ErrorText(json, 502));

    [Fact]
    public async Task CallbackReturnsTheCodeAndRejectsABadState()
    {
        var port = FreePort();
        var wait = OAuth.WaitForCodeAsync(port, "st", CancellationToken.None);
        using var http = new HttpClient();
        await Retry(() => http.GetAsync($"http://127.0.0.1:{port}/favicon.ico"));   // ruido del navegador: se ignora
        var ok = await Retry(() => http.GetAsync($"http://127.0.0.1:{port}/callback?code=abc%20d&state=st"));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("abc d", await wait);

        port = FreePort();
        wait = OAuth.WaitForCodeAsync(port, "st", CancellationToken.None);
        await Retry(() => http.GetAsync($"http://127.0.0.1:{port}/callback?code=x&state=otro"));
        await Assert.ThrowsAsync<ServiceException>(() => wait);
    }

    private static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    private static async Task<HttpResponseMessage> Retry(Func<Task<HttpResponseMessage>> go)
    {
        for (var i = 0; ; i++)
            try { return await go(); } catch (HttpRequestException) when (i < 20) { await Task.Delay(50); }   // el receptor tarda un instante en abrir el puerto
    }
}

/// <summary>Responde cada pedido según su URL, sin red.</summary>
sealed class Canned(Func<HttpRequestMessage, string, (HttpStatusCode, string)> reply) : HttpMessageHandler
{
    public readonly List<string> Seen = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
    {
        var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
        lock (Seen) Seen.Add($"{r.Method} {r.RequestUri!.AbsoluteUri}");   // las páginas de una lista llegan en paralelo
        var (code, json) = reply(r, body);
        return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

public class SpotifyTests
{
    private sealed class FakeTransport(Func<HttpMethod, string, string, (HttpStatusCode, string)> handler, bool available = true) : ISidecarTransport
    {
        public readonly List<string> Seen = [];
        public bool IsAvailable { get; set; } = available;
        public bool IsRunning => true;

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, HttpContent? content = null, CancellationToken ct = default)
        {
            var body = content is null ? "" : await content.ReadAsStringAsync(ct);
            lock (Seen) Seen.Add($"{method} {pathAndQuery}");
            var (code, json) = handler(method, pathAndQuery, body);
            return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task ConnectsWithOneClickOAuthAndDetectsPremiumVsFreeTier()
    {
        var polls = 0;
        var tr = new FakeTransport((m, p, _) =>
        {
            if (p == "/auth/start") return (HttpStatusCode.OK, """{"authUrl":"https://accounts.spotify.com/authorize?x=1","pending":true}""");
            if (p == "/auth/status")
            {
                polls++;
                if (polls == 1) return (HttpStatusCode.OK, """{"status":"pending"}""");
                return (HttpStatusCode.OK, """{"status":"ok","user":"Dante","tier":"premium","session":{"accessToken":"a","refreshToken":"r"}}""");
            }
            return (HttpStatusCode.NotFound, "{}");
        });

        using var api = new SpotifyApi(tr);
        string? opened = null, saved = null;
        api.SessionChanged += s => saved = s;
        var user = await api.SignInAsync(u => opened = u);
        Assert.Equal("https://accounts.spotify.com/authorize?x=1", opened);
        Assert.Equal("Dante", user);
        Assert.Equal("premium", api.Tier);
        Assert.True(api.IsReady);
        Assert.Contains("\"refreshToken\":\"r\"", saved!);
    }

    [Fact]
    public async Task FreeTierDisablesDirectResolveSoResolverUsesYtDlp()
    {
        var tr = new FakeTransport((_, p, _) => p == "/auth/restore"
            ? (HttpStatusCode.OK, """{"ok":true,"user":"FreeUser","tier":"free","session":{"accessToken":"a","refreshToken":"r"}}""")
            : (HttpStatusCode.NotFound, "{}"));
        using var api = new SpotifyApi(tr);
        await api.RestoreAsync("""{"accessToken":"a","refreshToken":"r"}""");
        Assert.True(api.SignedIn);
        Assert.False(api.IsReady);
    }

    [Fact]
    public async Task SearchesResolvesOggAndFetchesLyrics()
    {
        var tr = new FakeTransport((_, p, _) =>
        {
            if (p == "/auth/restore") return (HttpStatusCode.OK, """{"ok":true,"user":"Dante","tier":"premium","session":{"accessToken":"a","refreshToken":"r"}}""");
            if (p.StartsWith("/search?")) return (HttpStatusCode.OK, """{"tracks":[{"id":"sp1","title":"Time","artist":"Pink Floyd","album":"DSOTM","durationMs":413000}],"albums":[],"artists":[],"playlists":[]}""");
            if (p == "/resolve/sp1") return (HttpStatusCode.OK, """{"streamUrl":"http://127.0.0.1:5002/stream/sp1?t=x","codec":"ogg","sampleRate":44100,"bitrateKbps":320,"durationMs":413000}""");
            if (p == "/lyrics/sp1") return (HttpStatusCode.OK, """{"syncedLrc":"[00:10.00]Ticking away","plain":"Ticking away","source":"Spotify"}""");
            return (HttpStatusCode.NotFound, "{}");
        });

        using var api = new SpotifyApi(tr);
        await api.RestoreAsync("""{"accessToken":"a","refreshToken":"r"}""");

        var sr = await api.SearchAsync("time", SearchFilter.Tracks);
        var stream = await api.ResolveDirectAsync(sr.Tracks[0]);
        Assert.Equal("ogg", stream.Codec);
        Assert.Equal(44100, stream.SampleRate);
        Assert.Equal(320, stream.BitrateKbps);
        Assert.False(stream.IsFallback);

        var lrc = await api.LyricsAsync("sp1");
        Assert.Equal("[00:10.00]Ticking away", lrc!.SyncedLrc);

        await api.SignOutAsync();
        Assert.False(api.SignedIn);
    }
}

public class TidalTests
{
    private sealed class FakeTransport(Func<HttpMethod, string, string, (HttpStatusCode, string)> handler, bool available = true) : ISidecarTransport
    {
        public readonly List<string> Seen = [];
        public bool IsAvailable { get; set; } = available;
        public bool IsRunning => true;

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, HttpContent? content = null, CancellationToken ct = default)
        {
            var body = content is null ? "" : await content.ReadAsStringAsync(ct);
            lock (Seen) Seen.Add($"{method} {pathAndQuery}");
            var (code, json) = handler(method, pathAndQuery, body);
            return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task DeviceAuthPollsUntilOkAndStoresSession()
    {
        var polls = 0;
        var tr = new FakeTransport((m, p, b) =>
        {
            if (p == "/auth/device/start")
                return (HttpStatusCode.OK, """{"deviceCode":"dc1","userCode":"ABCDE","verificationUri":"https://link.tidal.com/ABCDE","expiresIn":60,"interval":1}""");
            if (p == "/auth/device/poll")
            {
                polls++;
                if (polls == 1) return (HttpStatusCode.OK, """{"status":"pending"}""");
                return (HttpStatusCode.OK, """{"status":"ok","user":"dante","session":{"accessToken":"acc","refreshToken":"ref","countryCode":"AR"}}""");
            }
            return (HttpStatusCode.NotFound, "{}");
        });

        using var api = new TidalApi(tr);
        string? saved = null;
        api.SessionChanged += s => saved = s;

        var code = await api.StartDeviceAuthAsync();
        Assert.Equal("ABCDE", code.UserCode);
        Assert.Equal("https://link.tidal.com/ABCDE", code.VerificationUri);

        // Acelera intervalo para el test
        var user = await api.WaitForDeviceAuthAsync(code with { Interval = 0 });
        Assert.Equal("dante", user);
        Assert.True(api.SignedIn);
        Assert.True(api.IsReady);
        Assert.Contains("\"refreshToken\":\"ref\"", saved!);
    }

    [Fact]
    public async Task SearchesTypedResultsResolvesDirectFlacAndFetchesLyrics()
    {
        var tr = new FakeTransport((m, p, _) =>
        {
            if (p == "/auth/restore")
                return (HttpStatusCode.OK, """{"ok":true,"user":"dante","session":{"accessToken":"a2"}}""");
            if (p.StartsWith("/search?"))
                return (HttpStatusCode.OK, """{"tracks":[{"id":"10","title":"Numb","artist":"Linkin Park","album":"Meteora","durationMs":185000,"coverUrl":"https://c/10"}],"albums":[{"id":"20","title":"Meteora","artist":"Linkin Park","year":2003,"trackCount":13}],"artists":[],"playlists":[]}""");
            if (p == "/resolve/10")
                return (HttpStatusCode.OK, """{"streamUrl":"http://127.0.0.1:5001/stream/10?t=x","codec":"flac","sampleRate":48000,"bitDepth":24,"bitrateKbps":1620,"durationMs":185000}""");
            if (p == "/lyrics/10")
                return (HttpStatusCode.OK, """{"syncedLrc":"[00:01.00]I'm tired","plain":"I'm tired","source":"TIDAL"}""");
            return (HttpStatusCode.NotFound, "{}");
        });

        using var api = new TidalApi(tr);
        Assert.Equal("dante", await api.RestoreAsync("""{"accessToken":"a1"}"""));

        var res = await api.SearchAsync("numb", SearchFilter.Albums);
        Assert.Contains("GET /search?q=numb&type=albums&limit=25", tr.Seen);
        Assert.Single(res.Tracks);
        Assert.Equal("Numb", res.Tracks[0].Title);
        Assert.Equal(2003, res.Albums[0].Year);

        var stream = await api.ResolveDirectAsync(res.Tracks[0]);
        Assert.Equal("flac", stream.Codec);
        Assert.Equal(48000, stream.SampleRate);
        Assert.Equal(24, stream.BitDepth);
        Assert.False(stream.IsFallback);

        var lrc = await api.LyricsAsync("10");
        Assert.Equal("[00:01.00]I'm tired", lrc!.SyncedLrc);
        Assert.Equal("TIDAL", lrc.Source);

        await api.SignOutAsync();
        Assert.False(api.SignedIn);
    }
}

public class YouTubeTests
{
    private sealed class FakeTransport(Func<HttpMethod, string, string, (HttpStatusCode, string)> handler, bool available = true) : ISidecarTransport
    {
        public readonly List<string> Seen = [];
        public bool IsAvailable { get; set; } = available;
        public bool IsRunning => true;

        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string pathAndQuery, HttpContent? content = null, CancellationToken ct = default)
        {
            var body = content is null ? "" : await content.ReadAsStringAsync(ct);
            lock (Seen) Seen.Add($"{method} {pathAndQuery}");
            var (code, json) = handler(method, pathAndQuery, body);
            return new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }

        public void Dispose() { }
    }

    [Fact]
    public async Task ConnectsWithGoogleWebViewAndPersistsSession()
    {
        var polls = 0;
        var tr = new FakeTransport((_, p, _) =>
        {
            if (p == "/auth/start") return (HttpStatusCode.OK, """{"pending":true}""");
            if (p == "/auth/status")
            {
                polls++;
                if (polls == 1) return (HttpStatusCode.OK, """{"status":"pending"}""");
                return (HttpStatusCode.OK, """{"status":"ok","user":"Dante YTM","session":{"cookies":{"SAPISID":"s1"}}}""");
            }
            return (HttpStatusCode.NotFound, "{}");
        });

        using var api = new YouTubeApi(tr);
        string? saved = null;
        api.SessionChanged += s => saved = s;
        var user = await api.SignInAsync();
        Assert.Equal("Dante YTM", user);
        Assert.True(api.SignedIn);
        Assert.True(api.IsReady);
        Assert.Contains("\"SAPISID\":\"s1\"", saved!);
    }

    [Fact]
    public async Task SearchesResolvesDirectOpusCreatesPlaylistAndFetchesLyrics()
    {
        var tr = new FakeTransport((m, p, b) =>
        {
            if (p == "/auth/restore")
                return (HttpStatusCode.OK, """{"ok":true,"user":"Dante","session":{"cookies":{"SAPISID":"s1"}}}""");
            if (p.StartsWith("/search?"))
                return (HttpStatusCode.OK, """{"tracks":[{"id":"dQw4w9WgXcQ","title":"Never Gonna Give You Up","artist":"Rick Astley","album":"Whenever You Need Somebody","durationMs":213000}],"albums":[],"artists":[],"playlists":[]}""");
            if (p == "/resolve/dQw4w9WgXcQ")
                return (HttpStatusCode.OK, """{"streamUrl":"http://127.0.0.1:5003/stream/dQw4w9WgXcQ?t=x","codec":"opus","sampleRate":48000,"bitrateKbps":160,"durationMs":213000}""");
            if (p == "/lyrics/dQw4w9WgXcQ")
                return (HttpStatusCode.OK, """{"syncedLrc":null,"plain":"We're no strangers to love","source":"YouTube Music"}""");
            if (m == HttpMethod.Post && p == "/library/playlists")
                return (HttpStatusCode.OK, """{"id":"PL123","name":"Roadtrip","trackCount":0}""");
            if (m == HttpMethod.Post && p == "/playlists/PL123/tracks")
                return (HttpStatusCode.OK, """{"ok":true}""");
            return (HttpStatusCode.NotFound, "{}");
        });

        using var api = new YouTubeApi(tr);
        Assert.Equal("Dante", await api.RestoreAsync("""{"cookies":{"SAPISID":"s1"}}"""));
        Assert.True(api.IsReady);

        var sr = await api.SearchAsync("never gonna", SearchFilter.Tracks);
        Assert.Single(sr.Tracks);
        Assert.Equal("yt", sr.Tracks[0].Service);

        var stream = await api.ResolveDirectAsync(sr.Tracks[0]);
        Assert.Equal("opus", stream.Codec);
        Assert.Equal(48000, stream.SampleRate);
        Assert.False(stream.IsFallback);

        var lrc = await api.LyricsAsync("dQw4w9WgXcQ");
        Assert.Equal("We're no strangers to love", lrc!.Plain);

        var pl = await api.CreatePlaylistAsync("Roadtrip");
        Assert.Equal("PL123", pl.Id);
        await api.AddTracksToPlaylistAsync(pl.Id, ["dQw4w9WgXcQ"]);
        Assert.Contains("POST /playlists/PL123/tracks", tr.Seen);

        await api.SignOutAsync();
        Assert.False(api.SignedIn);
    }
}
