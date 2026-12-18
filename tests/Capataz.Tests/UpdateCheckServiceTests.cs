using System.Net;
using System.Text;
using Capataz.Cli.Install;
using Capataz.Core;
using Capataz.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class UpdateCheckServiceTests
{
    private sealed class FakeHandler(Dictionary<string, string> routes) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(routes.TryGetValue(request.RequestUri!.ToString(), out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static (UpdateCheckService Service, UpdateStatusStore Store, FakeHandler Handler) Build(string current, bool check, string channel)
    {
        const string list = """[{"tag_name":"v0.2.0-beta.1","prerelease":true,"draft":false,"assets":[{"name":"release.json","browser_download_url":"https://dl/b/release.json"}]},{"tag_name":"v0.1.0","prerelease":false,"draft":false,"assets":[{"name":"release.json","browser_download_url":"https://dl/s/release.json"}]}]""";
        var handler = new FakeHandler(new()
        {
            ["https://api.github.com/repos/DaviLuisSantos/capataz/releases?per_page=30"] = list,
            ["https://dl/b/release.json"] = """{"version":"0.2.0-beta.1","assets":[]}""",
            ["https://dl/s/release.json"] = """{"version":"0.1.0","assets":[]}""",
        });
        var options = new CapatazOptions { Update = { Check = check, Channel = channel } };
        var store = new UpdateStatusStore(current);
        var service = new UpdateCheckService(
            new ReleaseFeed(new HttpClient(handler)), new OptionsMonitorStub(options), store, TimeProvider.System,
            NullLogger<UpdateCheckService>.Instance);
        return (service, store, handler);
    }

    private sealed class OptionsMonitorStub(CapatazOptions value) : IOptionsMonitor<CapatazOptions>
    {
        public CapatazOptions CurrentValue => value;
        public CapatazOptions Get(string? name) => value;
        public IDisposable? OnChange(Action<CapatazOptions, string?> listener) => null;
    }

    [Theory]
    [InlineData("0.1.0", "stable")]
    [InlineData("0.1.0-beta.3", "beta")]
    public void Default_channel_follows_the_version(string version, string expected) =>
        Assert.Equal(expected, UpdateOptions.DefaultChannelFor(version));

    [Fact]
    public void Explicit_channel_wins() =>
        Assert.Equal("stable", new UpdateOptions { Channel = "stable" }.Channel);

    [Fact]
    public async Task Check_off_does_not_query_the_feed()
    {
        var (service, store, handler) = Build("0.1.0", check: false, "beta");
        Assert.False(await service.CheckOnceAsync(CancellationToken.None));
        Assert.Equal(0, handler.Calls);
        Assert.False(store.Snapshot("beta").Available);
    }

    [Theory]
    [InlineData("beta", "0.1.0", "0.2.0-beta.1", true)]
    [InlineData("stable", "0.1.0", "0.1.0", false)]
    [InlineData("stable", "0.0.9", "0.1.0", true)]
    public async Task Available_follows_channel_and_version(string channel, string current, string latest, bool available)
    {
        var (service, store, _) = Build(current, check: true, channel);
        Assert.True(await service.CheckOnceAsync(CancellationToken.None));
        var snap = store.Snapshot(channel);
        Assert.Equal(latest, snap.Latest);
        Assert.Equal(available, snap.Available);
        Assert.Equal(channel, snap.Channel);
        Assert.NotNull(snap.CheckedAt);
    }
}
