using System.Net;
using System.Text;
using PowerBay.Streaming;

namespace PowerBay.Streaming.Tests;

public class LyricsResolverTests
{
    private sealed class FakeLrcHttp(Func<HttpRequestMessage, (HttpStatusCode, string)> fn) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls++;
            var (code, json) = fn(r);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class FakeMusicService(string id, RemoteLyrics? lrc) : IMusicService
    {
        public string Name => id;
        public string Id => id;
        public bool SignedIn => true;
        public Task<SearchResults> SearchAsync(string q, SearchFilter f = SearchFilter.Tracks, CancellationToken ct = default) => Task.FromResult(SearchResults.Empty);
        public Task<IReadOnlyList<RemoteList>> ListsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteList>>([]);
        public Task<IReadOnlyList<RemoteTrack>> ListTracksAsync(string listId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteTrack>>([]);
        public Task<RemoteLyrics?> LyricsAsync(string trackId, CancellationToken ct = default) => Task.FromResult(lrc);
    }

    [Fact]
    public async Task PrefersServiceSyncedLyricsOverLrcLib()
    {
        var http = new FakeLrcHttp(_ => (HttpStatusCode.OK, """{"syncedLyrics":"[00:01.00]from lrclib"}"""));
        var svc = new FakeMusicService("tidal", new RemoteLyrics("[00:01.00]from tidal", "plain", "TIDAL"));
        var res = new LyricsResolver(new LrcLibClient(new HttpClient(http)), id => id == "tidal" ? svc : null);

        var r = await res.ResolveAsync("pbstream://tidal/42", "Song", "Artist", "Alb", 200_000);
        Assert.Equal("[00:01.00]from tidal", r!.SyncedLrc);
        Assert.Equal("TIDAL", r.Source);
        Assert.Equal(0, http.Calls);
    }

    [Fact]
    public async Task FallsBackToLrcLibSyncedWhenServiceHasOnlyPlainOrMissing()
    {
        var http = new FakeLrcHttp(r =>
        {
            Assert.Contains("PowerBay/", r.Headers.UserAgent.ToString());
            return (HttpStatusCode.OK, """{"syncedLyrics":"[00:02.50]lrclib synced","plainLyrics":"lrclib plain"}""");
        });
        var svc = new FakeMusicService("spotify", new RemoteLyrics(null, "spotify plain only", "Spotify"));
        var res = new LyricsResolver(new LrcLibClient(new HttpClient(http)), id => id == "spotify" ? svc : null);

        var r = await res.ResolveAsync("pbstream://spotify/abc", "Song (Remastered)", "Artist", "Alb", 200_000);
        Assert.Equal("[00:02.50]lrclib synced", r!.SyncedLrc);
        Assert.Equal("LRCLIB", r.Source);
    }

    [Fact]
    public async Task KeepsServicePlainWhenLrcLibHasNothing()
    {
        var http = new FakeLrcHttp(_ => (HttpStatusCode.NotFound, "{}"));
        var svc = new FakeMusicService("spotify", new RemoteLyrics(null, "spotify plain", "Spotify"));
        var res = new LyricsResolver(new LrcLibClient(new HttpClient(http)), id => id == "spotify" ? svc : null);

        var r = await res.ResolveAsync("pbstream://spotify/xyz", "Song", "Artist", null, 180_000);
        Assert.Null(r!.SyncedLrc);
        Assert.Equal("spotify plain", r.Plain);
        Assert.Equal("Spotify", r.Source);
    }

    [Fact]
    public async Task CachesResolvedLyricsOnDisk()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pb-lrc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var http = new FakeLrcHttp(_ => (HttpStatusCode.OK, """{"syncedLyrics":"[00:05.00]cached"}"""));
            var res = new LyricsResolver(new LrcLibClient(new HttpClient(http)), null, null, dir);

            var r1 = await res.ResolveAsync("pbstream://yt/vid1", "Song", "Artist", null, 180_000);
            var r2 = await res.ResolveAsync("pbstream://yt/vid1", "Song", "Artist", null, 180_000);
            Assert.Equal("[00:05.00]cached", r1!.SyncedLrc);
            Assert.Equal("[00:05.00]cached", r2!.SyncedLrc);
            Assert.Equal(1, http.Calls);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void FormatsRealQualityLabelsPerService()
    {
        var tidal = new ResolvedStream("http://127.0.0.1/s", "", null, "flac", 1620, "1", 48000, 24, "tidal", false);
        Assert.Equal("TIDAL · 48 kHz · 24-bit · FLAC", StreamFormat.DescribeRemote("tidal", tidal));

        var spotify = new ResolvedStream("http://127.0.0.1/s", "", null, "ogg", 320, "2", 44100, null, "spotify", false);
        Assert.Equal("Spotify · 44.1 kHz · 320 kbps · OGG", StreamFormat.DescribeRemote("spotify", spotify));

        var fallback = new ResolvedStream("https://cdn/y", "", null, "opus", 129.4, "3", 48000, null, "spotify:yt", true);
        Assert.Equal("Spotify (YouTube) · 48 kHz · 129 kbps · OPUS", StreamFormat.DescribeRemote("spotify", fallback));
    }
}
