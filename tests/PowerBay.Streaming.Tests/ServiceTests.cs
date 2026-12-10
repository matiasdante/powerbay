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
    private const string Track = """
        {"id":"t1","name":"Bohemian Rhapsody","type":"track","duration_ms":354000,
         "artists":[{"name":"Queen"},{"name":"Otro"}],
         "album":{"name":"A Night at the Opera","images":[{"url":"https://i/640","width":640},{"url":"https://i/300","width":300}]},
         "external_ids":{"isrc":"GBUM71029604"}}
        """;

    [Fact]
    public void ParsesTrackAndSkipsLocalFilesAndEpisodes()
    {
        var t = SpotifyApi.ParseTrack(JsonDocument.Parse(Track).RootElement)!;
        Assert.Equal(("spotify", "t1", "Bohemian Rhapsody", "Queen, Otro", "Queen"), (t.Service, t.Id, t.Title, t.Artist, t.PrimaryArtist));
        Assert.Equal(("A Night at the Opera", 354000L, "GBUM71029604", "https://i/640"), (t.Album, t.DurationMs, t.Isrc, t.CoverUrl));
        Assert.Null(SpotifyApi.ParseTrack(JsonDocument.Parse("""{"id":"x","name":"n","is_local":true}""").RootElement));
        Assert.Null(SpotifyApi.ParseTrack(JsonDocument.Parse("""{"id":"x","name":"n","type":"episode"}""").RootElement));
    }

    [Fact]
    public async Task ValidatesCredentialsWithBasicAuthAndReportsRejection()
    {
        string? auth = null;
        var good = new Canned((r, b) => { auth = r.Headers.Authorization?.ToString(); return (HttpStatusCode.OK, """{"access_token":"a","expires_in":3600}"""); });
        var api = new SpotifyApi(new HttpClient(good)); api.Configure(" id ", " secret ", null);
        await api.ValidateCredentialsAsync();
        Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("id:secret")), auth);

        var bad = new Canned((_, _) => (HttpStatusCode.BadRequest, """{"error":"invalid_client","error_description":"Invalid client secret"}"""));
        api = new SpotifyApi(new HttpClient(bad)); api.Configure("id", "x", null);
        var ex = await Assert.ThrowsAsync<ServiceException>(() => api.ValidateCredentialsAsync());
        Assert.Contains("Invalid client secret", ex.Message);
    }

    [Fact]
    public async Task RefreshesTheAccessTokenAndReadsPlaylistItems()
    {
        var h = new Canned((r, body) =>
        {
            var u = r.RequestUri!.ToString();
            if (u.Contains("/api/token")) return (HttpStatusCode.OK, """{"access_token":"fresh","expires_in":3600}""");
            Assert.Equal("fresh", r.Headers.Authorization?.Parameter);
            if (u.Contains("/playlists/p1/items")) return (HttpStatusCode.OK, "{\"items\":[{\"item\":" + Track + "},{\"item\":null},{\"track\":{\"id\":\"e\",\"name\":\"n\",\"type\":\"episode\"}}],\"next\":null}");
            return (HttpStatusCode.NotFound, "{}");
        });
        var api = new SpotifyApi(new HttpClient(h)); api.Configure("id", "secret", "refresh1");
        Assert.True(api.SignedIn);
        var tracks = await api.ListTracksAsync("p1");
        Assert.Single(tracks);
        Assert.Contains(h.Seen, s => s.Contains("grant_type") || s.Contains("/api/token"));
    }

    [Fact]
    public async Task ReadsEveryPageOfLikedSongsInOrder()
    {
        // 120 canciones guardadas: 3 páginas de 50 (la última con 20), pedidas a la vez y devueltas en el orden de la lista
        var h = new Canned((r, _) =>
        {
            var u = r.RequestUri!;
            if (u.AbsolutePath.EndsWith("/api/token")) return (HttpStatusCode.OK, """{"access_token":"a","expires_in":3600}""");
            Assert.Equal("/v1/me/tracks", u.AbsolutePath);
            var q = System.Web.HttpUtility.ParseQueryString(u.Query);
            var offset = int.Parse(q["offset"]!);
            var items = Enumerable.Range(offset, Math.Min(50, 120 - offset)).Select(n => "{\"added_at\":\"2026-01-01T00:00:00Z\",\"track\":{\"id\":\"t" + n + "\",\"name\":\"n" + n + "\",\"type\":\"track\"}}");
            return (HttpStatusCode.OK, "{\"items\":[" + string.Join(",", items) + "],\"total\":120,\"limit\":50,\"offset\":" + offset + "}");
        });
        var api = new SpotifyApi(new HttpClient(h)); api.Configure("id", "secret", "r");
        var tracks = await api.ListTracksAsync("liked");
        Assert.Equal(Enumerable.Range(0, 120).Select(n => $"t{n}"), tracks.Select(t => t.Id));
        Assert.Equal(3, h.Seen.Count(s => s.Contains("/me/tracks")));
    }

    [Fact]
    public async Task RetriesWhenSpotifyAsksToSlowDown()
    {
        var calls = 0;
        var h = new Canned((r, _) => r.RequestUri!.AbsolutePath.EndsWith("/api/token") ? (HttpStatusCode.OK, """{"access_token":"a","expires_in":3600}""")
            : Interlocked.Increment(ref calls) == 1 ? (HttpStatusCode.TooManyRequests, "{}")
            : (HttpStatusCode.OK, "{\"items\":[{\"track\":" + Track + "}],\"total\":1}"));
        var api = new SpotifyApi(new HttpClient(h)); api.Configure("id", "secret", "r");
        Assert.Single(await api.ListTracksAsync("liked"));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task NotOwnedPlaylistGivesAReadableError()
    {
        var h = new Canned((r, _) => r.RequestUri!.ToString().Contains("/api/token") ? (HttpStatusCode.OK, """{"access_token":"a"}""") : (HttpStatusCode.Forbidden, """{"error":{"status":403,"message":"Forbidden"}}"""));
        var api = new SpotifyApi(new HttpClient(h)); api.Configure("id", "secret", "r");
        var ex = await Assert.ThrowsAsync<ServiceException>(() => api.ListTracksAsync("p2"));
        Assert.Contains("tuyas o colaborativas", ex.Message);
    }

    [Fact]
    public async Task SignOutForgetsTheSessionAndNotifies()
    {
        var api = new SpotifyApi(new HttpClient(new Canned((_, _) => (HttpStatusCode.OK, "{}")))); api.Configure("id", "s", "r");
        var told = "unset"; api.RefreshTokenChanged += t => told = t;
        api.SignOut();
        Assert.False(api.SignedIn); Assert.Null(told);
        await Assert.ThrowsAsync<ServiceException>(() => api.MeAsync());
    }
}

public class TidalTests
{
    [Theory]
    [InlineData("PT3M45S", 225_000L)]
    [InlineData("PT1H2M3.5S", 3_723_500L)]
    [InlineData("nope", 0L)]
    [InlineData(null, 0L)]
    public void ParsesIsoDurations(string? iso, long ms) => Assert.Equal(ms, TidalApi.DurationMs(iso));

    [Theory]
    [InlineData("/playlists/x/relationships/items?page%5Bcursor%5D=c", "https://openapi.tidal.com/v2/playlists/x/relationships/items?page%5Bcursor%5D=c")]
    [InlineData("/v2/tracks?x=1", "https://openapi.tidal.com/v2/tracks?x=1")]
    [InlineData("https://openapi.tidal.com/v2/tracks", "https://openapi.tidal.com/v2/tracks")]
    public void ResolvesNextLinks(string next, string expected) => Assert.Equal(expected, TidalApi.Absolute(next));

    [Fact]
    public void ParsesJsonApiTracksWithIncludedArtistsAndAlbums()
    {
        const string json = """
        {"data":[
          {"id":"1","type":"tracks","attributes":{"title":"Song","version":"Remastered","duration":"PT3M45S","isrc":"AAA"},
           "relationships":{"artists":{"data":[{"id":"a1","type":"artists"},{"id":"a2","type":"artists"}]},"albums":{"data":[{"id":"al","type":"albums"}]}}},
          {"id":"2","type":"tracks","attributes":{"duration":"PT1S"}}],
         "included":[{"id":"a1","type":"artists","attributes":{"name":"Uno"}},{"id":"a2","type":"artists","attributes":{"name":"Dos"}},{"id":"al","type":"albums","attributes":{"title":"Disco"}}]}
        """;
        var r = TidalApi.ParseTracks(JsonDocument.Parse(json).RootElement);
        var t = Assert.Single(r);   // la pista sin título se descarta
        Assert.Equal(("tidal", "1", "Song (Remastered)", "Uno, Dos", "Disco", 225_000L, "AAA"), (t.Service, t.Id, t.Title, t.Artist, t.Album, t.DurationMs, t.Isrc));
    }

    [Fact]
    public void TakesTheAlbumCoverFromIncludedArtworks()
    {
        const string json = """
        {"data":[{"id":"1","type":"tracks","attributes":{"title":"Song"},"relationships":{"albums":{"data":[{"id":"al","type":"albums"}]}}}],
         "included":[
           {"id":"al","type":"albums","attributes":{"title":"Disco"},"relationships":{"coverArt":{"data":[{"id":"ar","type":"artworks"}]}}},
           {"id":"ar","type":"artworks","attributes":{"files":[
             {"href":"https://resources.tidal.com/1280.jpg","meta":{"width":1280,"height":1280}},
             {"href":"https://resources.tidal.com/320.jpg","meta":{"width":320,"height":320}},
             {"href":"https://resources.tidal.com/80.jpg","meta":{"width":80,"height":80}}]}}]}
        """;
        var t = Assert.Single(TidalApi.ParseTracks(JsonDocument.Parse(json).RootElement));
        Assert.Equal("https://resources.tidal.com/320.jpg", t.CoverUrl);   // la más chica que llega a 160
    }

    [Fact]
    public void NoCoverWhenTheAlbumHasNoArtwork()
    {
        const string json = """{"data":[{"id":"1","type":"tracks","attributes":{"title":"Song"},"relationships":{"albums":{"data":[{"id":"al","type":"albums"}]}}}],"included":[{"id":"al","type":"albums","attributes":{"title":"Disco"}}]}""";
        Assert.Null(Assert.Single(TidalApi.ParseTracks(JsonDocument.Parse(json).RootElement)).CoverUrl);
    }

    [Fact]
    public async Task AsksForCoversAndFallsBackWithoutThemIfTidalRejectsTheInclude()
    {
        var h = new Canned((r, _) =>
        {
            var u = r.RequestUri!.ToString();
            if (u.Contains("/auth.tidal.com")) return (HttpStatusCode.OK, """{"access_token":"a","expires_in":86400}""");
            if (u.Contains("albums.coverArt")) return (HttpStatusCode.BadRequest, "{}");
            return (HttpStatusCode.OK, """{"data":[{"id":"3","type":"tracks","attributes":{"title":"C"}}]}""");
        });
        var api = new TidalApi(new HttpClient(h)); api.Configure("cid", "refresh");
        var r = await api.TracksAsync(["3"]);
        Assert.Equal(["C"], r.Select(t => t.Title));
        Assert.Contains(h.Seen, s => s.Contains("albums.coverArt"));
    }

    [Fact]
    public async Task SearchAsksForIdsThenResolvesThemInOrderAndSkipsVideos()
    {
        var h = new Canned((r, _) =>
        {
            var u = r.RequestUri!.ToString();
            if (u.Contains("/auth.tidal.com")) return (HttpStatusCode.OK, """{"access_token":"a","expires_in":86400}""");
            Assert.Contains("vnd.api+json", r.Headers.Accept.ToString());
            if (u.Contains("/searchResults/")) return (HttpStatusCode.OK, """{"data":[{"id":"9","type":"tracks"},{"id":"v","type":"videos"},{"id":"3","type":"tracks"}]}""");
            if (u.Contains("/tracks?")) return (HttpStatusCode.OK, """{"data":[{"id":"3","type":"tracks","attributes":{"title":"C"}},{"id":"9","type":"tracks","attributes":{"title":"N"}}]}""");
            return (HttpStatusCode.NotFound, "{}");
        });
        var api = new TidalApi(new HttpClient(h)); api.Configure("cid", "refresh");
        var r = await api.SearchAsync("bohemian rhapsody");
        Assert.Equal(["N", "C"], r.Select(t => t.Title));
        Assert.Contains(h.Seen, s => s.Contains("/searchResults/bohemian%20rhapsody/relationships/tracks"));
        Assert.Contains(h.Seen, s => s.Contains("filter[id]=9,3") || s.Contains("filter%5Bid%5D=9,3") || s.Contains("filter%5Bid%5D=9%2C3"));
    }
}
