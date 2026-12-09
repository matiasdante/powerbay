using System.Net;
using System.Security.Cryptography;
using System.Text;
using PowerBay.Streaming;

namespace PowerBay.Streaming.Tests;

public class UpdateCheckerTests
{
    [Theory]
    [InlineData("v0.2.2", "0.2.1", true)]
    [InlineData("0.10.0", "0.9.9", true)]        // numérico, no de texto
    [InlineData("1.0.0", "0.2.1", true)]
    [InlineData("v0.2.1", "0.2.1", false)]
    [InlineData("0.2.0", "0.2.1", false)]
    [InlineData("0.2.1", "0.2.1+abc1234", false)]  // versión informativa con commit
    [InlineData("0.3.0", "0.3.0-beta.1", true)]    // la final le gana a su prerelease
    [InlineData("0.3.0-beta.1", "0.3.0", false)]
    [InlineData("0.2", "0.1.9", true)]
    [InlineData("basura", "0.2.1", false)]          // nunca avisa por algo que no entiende
    [InlineData("0.3.0", "", false)]
    [InlineData(null, "0.2.1", false)]
    public void ComparesVersions(string? latest, string? current, bool newer) => Assert.Equal(newer, UpdateChecker.IsNewer(latest, current));

    private const string Latest = """
        {"tag_name":"v0.3.0","html_url":"https://github.com/matiasdante/powerbay/releases/tag/v0.3.0","draft":false,"prerelease":false,
         "assets":[{"name":"PowerBay-native-x64.zip","browser_download_url":"https://github.com/x/native.zip"},
                   {"name":"PowerBay-0.3.0-x64-setup.exe","browser_download_url":"https://github.com/x/setup.exe"},
                   {"name":"SHA256SUMS.txt","browser_download_url":"https://github.com/x/SHA256SUMS.txt"}]}
        """;

    [Fact]
    public void ParsesTheReleaseAndPicksTheInstaller()
    {
        var r = UpdateChecker.Parse(Latest)!;
        Assert.Equal("v0.3.0", r.Tag);
        Assert.Equal("https://github.com/matiasdante/powerbay/releases/tag/v0.3.0", r.PageUrl);
        Assert.Equal("PowerBay-0.3.0-x64-setup.exe", r.InstallerName);
        Assert.Equal("https://github.com/x/setup.exe", r.InstallerUrl);
        Assert.Equal("https://github.com/x/SHA256SUMS.txt", r.SumsUrl);
    }

    [Theory]
    [InlineData("""{"tag_name":"v9.0.0","html_url":"u","prerelease":true}""")]
    [InlineData("""{"tag_name":"v9.0.0","html_url":"u","draft":true}""")]
    [InlineData("""{"tag_name":"nightly","html_url":"u"}""")]
    [InlineData("""{"message":"Not Found"}""")]
    public void IgnoresDraftsPrereleasesAndUnknownTags(string json) => Assert.Null(UpdateChecker.Parse(json));

    [Theory]
    [InlineData("http://github.com/x")]              // sin TLS
    [InlineData("https://github.com.evil.example/x")]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("no es una url")]
    public void RefusesUrlsThatAreNotHttpsGitHub(string url) =>
        Assert.Null(UpdateChecker.Parse($$"""{"tag_name":"v9.0.0","html_url":"{{url}}"}"""));

    [Fact]
    public async Task LatestSendsAUserAgentAndReturnsTheRelease()
    {
        var h = new Canned((r, _) => (HttpStatusCode.OK, Latest));
        var rel = await new UpdateChecker(new HttpClient(h)).LatestAsync();
        Assert.Equal("v0.3.0", rel!.Tag);
        Assert.Equal(["GET https://api.github.com/repos/matiasdante/powerbay/releases/latest"], h.Seen);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]          // límite de la API
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task LatestIsNullWhenTheApiRefuses(HttpStatusCode code) =>
        Assert.Null(await new UpdateChecker(new HttpClient(new Canned((_, _) => (code, "{}")))).LatestAsync());

    [Fact]
    public async Task LatestIsNullOffline() =>
        Assert.Null(await new UpdateChecker(new HttpClient(new Offline())).LatestAsync());

    [Fact]
    public async Task LatestIsNullOnGarbage() =>
        Assert.Null(await new UpdateChecker(new HttpClient(new Canned((_, _) => (HttpStatusCode.OK, "<html>")))).LatestAsync());

    [Fact]
    public void FindsTheSumOfAFileInSha256Sums()
    {
        var a = new string('a', 64); var b = new string('B', 64);
        var sums = $"{a}  PowerBay-0.3.0-x64-setup.exe\r\n{b} *PowerBay-native-x64.zip\n";
        Assert.Equal(a, UpdateChecker.SumFor(sums, "PowerBay-0.3.0-x64-setup.exe"));
        Assert.Equal(b, UpdateChecker.SumFor(sums, "PowerBay-native-x64.zip"));
        Assert.Null(UpdateChecker.SumFor(sums, "otro.exe"));
    }

    [Fact]
    public async Task DownloadKeepsTheInstallerOnlyWhenTheHashMatches()
    {
        var payload = "instalador de mentira"u8.ToArray();
        var good = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        var dir = Path.Combine(Path.GetTempPath(), "pb-upd-" + Guid.NewGuid().ToString("N"));
        try
        {
            string Sums(string h) => $"{h}  PowerBay-0.3.0-x64-setup.exe";
            HttpClient Client(string sumsHash) => new(new Canned((r, _) =>
                (HttpStatusCode.OK, r.RequestUri!.AbsolutePath == "/x/SHA256SUMS.txt" ? Sums(sumsHash) : Encoding.ASCII.GetString(payload))));
            var rel = UpdateChecker.Parse(Latest)!;

            var path = await new UpdateChecker(Client(good)).DownloadInstallerAsync(rel, dir);
            Assert.Equal(Path.Combine(dir, "PowerBay-0.3.0-x64-setup.exe"), path);
            Assert.Equal(payload, await File.ReadAllBytesAsync(path!));

            Assert.Null(await new UpdateChecker(Client(new string('0', 64))).DownloadInstallerAsync(rel, dir));
            Assert.False(File.Exists(Path.Combine(dir, "PowerBay-0.3.0-x64-setup.exe")));   // el que no coincide se borra
            Assert.Null(await new UpdateChecker(Client(good)).DownloadInstallerAsync(rel with { SumsUrl = null }, dir));   // sin sumas no se instala nada
        }
        finally { try { Directory.Delete(dir, true); } catch { /* ya no está */ } }
    }

    private sealed class Offline : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => throw new HttpRequestException("sin internet");
    }
}
