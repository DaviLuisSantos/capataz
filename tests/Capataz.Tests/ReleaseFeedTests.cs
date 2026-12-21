using System.Net;
using System.Security.Cryptography;
using System.Text;
using Capataz.Cli.Install;

namespace Capataz.Tests;

public class ReleaseFeedTests
{
    private sealed class FakeHandler(Dictionary<string, byte[]> routes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            return Task.FromResult(routes.TryGetValue(url, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static readonly byte[] Zip = Encoding.UTF8.GetBytes("pacote");

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private static ReleaseFeed Feed(string sha)
    {
        const string api = "https://api.github.com/repos/DaviLuisSantos/capataz/releases?per_page=30";
        string Rel(string tag, bool pre, bool draft = false) =>
            $$"""{"tag_name":"{{tag}}","prerelease":{{pre.ToString().ToLower()}},"draft":{{draft.ToString().ToLower()}},"assets":[{"name":"release.json","browser_download_url":"https://dl/{{tag}}/release.json"},{"name":"capataz-x-win-x64.zip","browser_download_url":"https://dl/{{tag}}/pkg.zip"}]}""";
        var list = $"[{Rel("v0.1.0-beta.2", true)},{Rel("v0.1.0-beta.10", true)},{Rel("v0.1.0-rc.1", true, draft: true)},{Rel("v0.0.9", false)}]";
        var routes = new Dictionary<string, byte[]> { [api] = Encoding.UTF8.GetBytes(list) };
        foreach (var (tag, ver) in new[] { ("v0.1.0-beta.2", "0.1.0-beta.2"), ("v0.1.0-beta.10", "0.1.0-beta.10"), ("v0.0.9", "0.0.9") })
        {
            routes[$"https://dl/{tag}/release.json"] = Encoding.UTF8.GetBytes(
                $$"""{"version":"{{ver}}","channel":"x","assets":[{"name":"capataz-x-win-x64.zip","rid":"win-x64","sha256":"{{sha}}"}]}""");
            routes[$"https://dl/{tag}/pkg.zip"] = Zip;
        }
        return new ReleaseFeed(new HttpClient(new FakeHandler(routes)));
    }

    [Fact]
    public void SemVersion_orders_prereleases()
    {
        Assert.True(SemVersion.Compare("0.1.0-beta.10", "0.1.0-beta.2") > 0);
        Assert.True(SemVersion.Compare("1.0.0", "1.0.0-rc.1") > 0);
        Assert.True(SemVersion.Compare("1.0.0+abc", "1.0.0") == 0);
    }

    [Fact]
    public async Task Picks_release_by_channel_and_version()
    {
        var feed = Feed(Sha(Zip));
        var beta = await feed.LatestAsync(UpdateChannel.Beta, CancellationToken.None);
        var stable = await feed.LatestAsync(UpdateChannel.Stable, CancellationToken.None);
        var pinned = await feed.ByVersionAsync("0.1.0-beta.2", CancellationToken.None);
        Assert.Equal("0.1.0-beta.10", beta!.Version);
        Assert.Equal("0.0.9", stable!.Version);
        Assert.Equal("v0.1.0-beta.2", pinned!.Tag);
        Assert.Equal("https://dl/v0.0.9/pkg.zip", stable.Assets[0].DownloadUrl);
    }

    [Fact]
    public async Task Download_with_wrong_hash_deletes_file_and_throws()
    {
        var file = Path.Combine(Path.GetTempPath(), $"capataz-feed-{Guid.NewGuid():N}.zip");
        try
        {
            var good = Feed(Sha(Zip));
            var asset = (await good.LatestAsync(UpdateChannel.Stable, CancellationToken.None))!.Assets[0];
            await good.DownloadAsync(asset, file, CancellationToken.None);
            Assert.True(File.Exists(file));

            var bad = Feed(new string('0', 64));
            var badAsset = (await bad.LatestAsync(UpdateChannel.Stable, CancellationToken.None))!.Assets[0];
            await Assert.ThrowsAsync<InvalidDataException>(() => bad.DownloadAsync(badAsset, file, CancellationToken.None));
            Assert.False(File.Exists(file));
        }
        finally { if (File.Exists(file)) File.Delete(file); }
    }

    [Fact]
    public async Task Configured_feed_base_replaces_the_github_api()
    {
        var routes = new Dictionary<string, byte[]>
        {
            ["http://127.0.0.1:9/releases"] = Encoding.UTF8.GetBytes(
                """[{"tag_name":"v2.0.0","prerelease":false,"draft":false,"assets":[{"name":"release.json","browser_download_url":"http://127.0.0.1:9/dl/release.json"},{"name":"pkg.zip","browser_download_url":"http://127.0.0.1:9/dl/pkg.zip"}]}]"""),
            ["http://127.0.0.1:9/dl/release.json"] = Encoding.UTF8.GetBytes(
                $$"""{"version":"2.0.0","channel":"stable","assets":[{"name":"pkg.zip","rid":"win-x64","sha256":"{{Sha(Zip)}}"}]}"""),
            ["http://127.0.0.1:9/dl/pkg.zip"] = Zip,
        };
        var feed = new ReleaseFeed(new HttpClient(new FakeHandler(routes)), feedBase: "http://127.0.0.1:9/");
        var latest = await feed.LatestAsync(UpdateChannel.Stable, CancellationToken.None);
        Assert.Equal("2.0.0", latest!.Version);
        Assert.Equal("http://127.0.0.1:9/dl/pkg.zip", latest.Assets[0].DownloadUrl);
    }
}