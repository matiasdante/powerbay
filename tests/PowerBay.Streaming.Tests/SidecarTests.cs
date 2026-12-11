using PowerBay.Streaming;

namespace PowerBay.Streaming.Tests;

public class SidecarTests
{
    private sealed class FakeTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class FakeDirect(string serviceId, Func<RemoteTrack, CancellationToken, Task<ResolvedStream>> fn, bool ready = true)
        : IDirectStreamResolver
    {
        public int Calls;
        public string ServiceId { get; } = serviceId;
        public bool IsReady { get; set; } = ready;

        public Task<ResolvedStream> ResolveDirectAsync(RemoteTrack track, CancellationToken ct = default)
        {
            Calls++;
            return fn(track, ct);
        }
    }

    private sealed class FakeYtRunner : IProcessRunner
    {
        public int Searches, Resolves;
        public Task<(int, string, string)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
        {
            if (args.Any(a => a.StartsWith("ytsearch")))
            {
                Searches++;
                return Task.FromResult((0, """{"entries":[{"id":"yt1","title":"Song","channel":"Artist - Topic","duration":180}]}""", ""));
            }
            Resolves++;
            return Task.FromResult((0, """{"id":"yt1","url":"https://cdn/yt1?expire=4102444800","acodec":"opus","abr":128}""", ""));
        }
    }

    private static RemoteTrack Track(string service, string id) =>
        new(service, id, "Song", "Artist", "Album", 180_000, null, null);

    [Fact]
    public void ParsesHandshakeAndRejectsInvalidOnes()
    {
        var hs = SidecarHost.ParseHandshake("""{"port":51234,"token":"abc123"}""");
        Assert.Equal(51234, hs.Port);
        Assert.Equal("abc123", hs.Token);

        Assert.Throws<ServiceException>(() => SidecarHost.ParseHandshake("""{"port":0,"token":"abc"}"""));
        Assert.Throws<ServiceException>(() => SidecarHost.ParseHandshake("""{"port":51234}"""));
    }

    [Fact]
    public async Task SidecarHostStartsReadsHandshakeAndClosesOnStdinEof()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Proceso PowerShell ligero que imprime el handshake en stdout y espera EOF de stdin.
        var ps = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        const string script = "[Console]::Out.WriteLine('{\"port\":43210,\"token\":\"tok99\"}'); [Console]::Out.Flush(); while ($null -ne [Console]::In.ReadLine()) {}";
        using var host = new SidecarHost(ps, ["-NoProfile", "-Command", script]);
        await host.EnsureStartedAsync(TimeSpan.FromSeconds(10));
        Assert.True(host.IsRunning);
        Assert.Equal(43210, host.Port);
        Assert.Equal("tok99", host.Token);
        Assert.Equal("http://127.0.0.1:43210/stream/1?t=tok99", host.WithToken("/stream/1"));

        var exited = new TaskCompletionSource();
        host.Exited += _ => exited.TrySetResult();
        host.Dispose();
        var done = await Task.WhenAny(exited.Task, Task.Delay(3000));
        Assert.Same(exited.Task, done);
        Assert.False(host.IsRunning);
    }

    [Fact]
    public async Task UsesDirectResolverFirstWhenReady()
    {
        var yt = new FakeYtRunner();
        var direct = new FakeDirect("tidal", (t, _) => Task.FromResult(
            new ResolvedStream("http://127.0.0.1:9999/stream/1?t=x", "", null, "flac", 1411, t.Id, 44100, 16, "tidal", false)));
        var resolver = new StreamResolver(new YtDlp("yt-dlp", yt), [direct]);

        var s = await resolver.ResolveAsync(Track("tidal", "1"));
        Assert.Equal("http://127.0.0.1:9999/stream/1?t=x", s.Url);
        Assert.False(s.IsFallback);
        Assert.Equal(44100, s.SampleRate);
        Assert.Equal(16, s.BitDepth);
        Assert.Equal(1, direct.Calls);
        Assert.Equal(0, yt.Searches);
    }

    [Fact]
    public async Task DirectFailureTripsCooldownForFiveMinutesAndFallsBackToYtDlp()
    {
        var clock = new FakeTime(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));
        var yt = new FakeYtRunner();
        var shouldFail = true;
        var direct = new FakeDirect("spotify", (t, _) =>
        {
            if (shouldFail) throw new ServiceException("premium required");
            return Task.FromResult(new ResolvedStream("http://127.0.0.1:8888/stream/" + t.Id, "", null, "ogg", 320, t.Id, 44100, null, "spotify", false));
        });
        var resolver = new StreamResolver(new YtDlp("yt-dlp", yt), [direct], TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), clock);
        var events = new List<(string Service, string Reason)>();
        resolver.FallbackActivated += (svc, why) => events.Add((svc, why));

        // Primer intento: falla directo -> fallback yt-dlp y marca caído 5 minutos
        var s1 = await resolver.ResolveAsync(Track("spotify", "a"));
        Assert.True(s1.IsFallback);
        Assert.Equal("spotify:yt", s1.Provider);
        Assert.Equal(1, direct.Calls);
        Assert.Equal(1, yt.Resolves);
        Assert.Single(events);
        Assert.True(resolver.IsServiceDown("spotify"));

        // 2 minutos después: sigue caído, salta directo sin esperar ni incrementar direct.Calls
        clock.Advance(TimeSpan.FromMinutes(2));
        var s2 = await resolver.ResolveAsync(Track("spotify", "b"));
        Assert.True(s2.IsFallback);
        Assert.Equal(1, direct.Calls);
        Assert.Equal(2, yt.Resolves);

        // Pasados 5 minutos: se recupera y vuelve a usar el resolver directo
        clock.Advance(TimeSpan.FromMinutes(4));
        shouldFail = false;
        Assert.False(resolver.IsServiceDown("spotify"));
        var s3 = await resolver.ResolveAsync(Track("spotify", "c"));
        Assert.False(s3.IsFallback);
        Assert.Equal("spotify", s3.Provider);
        Assert.Equal(2, direct.Calls);
    }

    [Fact]
    public async Task DirectTimeoutTripsFallbackWithoutHanging()
    {
        var yt = new FakeYtRunner();
        var direct = new FakeDirect("tidal", async (t, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            return new ResolvedStream("http://127.0.0.1:1/x", "", null, "flac", null, t.Id);
        });
        var resolver = new StreamResolver(new YtDlp("yt-dlp", yt), [direct], directTimeout: TimeSpan.FromMilliseconds(80));
        string? notice = null;
        resolver.FallbackActivated += (_, why) => notice = why;

        var s = await resolver.ResolveAsync(Track("tidal", "slow"));
        Assert.True(s.IsFallback);
        Assert.NotNull(notice);
        Assert.True(resolver.IsServiceDown("tidal"));
    }

    [Fact]
    public void PagedEndpointClampsLimitAtFifty()
    {
        Assert.Equal("/playlists/abc/tracks?offset=0&limit=50", SidecarApiClient.PagedEndpoint("/playlists/abc/tracks", -5, 250));
        Assert.Equal("/library/tracks?offset=50&limit=50", SidecarApiClient.PagedEndpoint("/library/tracks", 50, 50));
        Assert.Equal("/albums/9/tracks?offset=0&limit=1", SidecarApiClient.PagedEndpoint("/albums/9/tracks", 0, 0));
    }

    private sealed class FakePagedService(int count) : IMusicService
    {
        public string Name => "Fake";
        public string Id => "fake";
        public bool SignedIn => true;
        public Task<SearchResults> SearchAsync(string query, SearchFilter filter = SearchFilter.Tracks, CancellationToken ct = default) => Task.FromResult(SearchResults.Empty);
        public Task<IReadOnlyList<RemoteList>> ListsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RemoteList>>([]);
        public Task<IReadOnlyList<RemoteTrack>> ListTracksAsync(string listId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RemoteTrack>>(Enumerable.Range(1, count).Select(i => Track("fake", i.ToString())).ToList());
    }

    [Fact]
    public async Task DefaultMusicServicePagingSlicesFiftyPerPage()
    {
        IMusicService svc = new FakePagedService(120);
        var p1 = await svc.ListTracksPageAsync("l1", offset: 0, limit: 50);
        Assert.Equal(50, p1.Tracks.Count);
        Assert.Equal(120, p1.Total);
        Assert.True(p1.HasMore);

        var p3 = await svc.ListTracksPageAsync("l1", offset: 100, limit: 50);
        Assert.Equal(20, p3.Tracks.Count);
        Assert.False(p3.HasMore);
    }
}
