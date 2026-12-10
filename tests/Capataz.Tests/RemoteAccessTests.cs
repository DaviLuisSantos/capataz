using System.Net;
using System.Net.Http.Headers;
using Capataz.Cli;
using Capataz.Core.Config;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>Remote mode (#43): token on every request not from loopback, loopback unchanged, the Web UI cookie.</summary>
public class RemoteAccessTests
{
    private const string RemoteIpHeader = "X-Test-Remote-Ip";

    /// <summary>The TestServer has no remote address; this header gives the request one.</summary>
    private sealed class RemoteIpStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.TryGetValue(RemoteIpHeader, out var ip))
                    context.Connection.RemoteIpAddress = IPAddress.Parse(ip.ToString());
                await nxt();
            });
            next(app);
        };
    }

    private sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        private readonly WebApplicationFactory<Program> _factory;

        public Host(bool remote)
        {
            if (remote)
                _root.Settings["Capataz:Remote:Listen"] = "0.0.0.0:5317";
            _factory = _root.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, RemoteIpStartupFilter>()));
            Client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        }

        public HttpClient Client { get; }
        public RemoteToken Token => _factory.Services.GetRequiredService<RemoteToken>();

        public void Dispose()
        {
            Client.Dispose();
            _factory.Dispose();
            _root.Dispose();
        }
    }

    private static HttpRequestMessage Remote(string path, string? bearer = null, string host = "capataz.tailnet:5317")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add(RemoteIpHeader, "100.64.0.7");
        request.Headers.Host = host;
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    [Fact]
    public async Task Remote_request_without_or_with_a_wrong_token_is_401()
    {
        using var host = new Host(remote: true);
        host.Token.GetOrCreate();

        var none = await host.Client.SendAsync(Remote("/health"));
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal("Bearer", none.Headers.WwwAuthenticate.ToString());

        var wrong = await host.Client.SendAsync(Remote("/health", bearer: "not-the-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        var wrongCookie = Remote("/health");
        wrongCookie.Headers.Add("Cookie", $"{RemoteAccess.CookieName}=nope");
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(wrongCookie)).StatusCode);
    }

    [Fact]
    public async Task Remote_request_with_the_token_is_answered_whatever_the_host()
    {
        using var host = new Host(remote: true);
        var token = host.Token.GetOrCreate();

        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(Remote("/health", token))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(Remote("/health", token, host: "192.168.0.10:5317"))).StatusCode);
        // An API endpoint too, not only /health.
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(Remote("/jobs", token))).StatusCode);
    }

    [Fact]
    public async Task Loopback_needs_no_token_and_still_refuses_foreign_hosts()
    {
        using var host = new Host(remote: true);
        host.Token.GetOrCreate();

        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/health")).StatusCode);

        var local = new HttpRequestMessage(HttpMethod.Get, "/health");
        local.Headers.Add(RemoteIpHeader, "127.0.0.1");
        local.Headers.Host = "127.0.0.1:5317";
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(local)).StatusCode);

        // DNS rebinding: a loopback connection addressed to a foreign name.
        var rebound = new HttpRequestMessage(HttpMethod.Get, "/health");
        rebound.Headers.Add(RemoteIpHeader, "127.0.0.1");
        rebound.Headers.Host = "evil.example.com";
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await host.Client.SendAsync(rebound)).StatusCode);
    }

    [Fact]
    public async Task Without_remote_mode_other_machines_are_refused_even_with_a_token()
    {
        using var host = new Host(remote: false);
        var token = host.Token.GetOrCreate();

        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await host.Client.SendAsync(Remote("/health", token))).StatusCode);
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await host.Client.SendAsync(Remote("/health", token, host: "localhost:5317"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Web_ui_trades_the_token_in_the_url_for_a_strict_http_only_cookie()
    {
        using var host = new Host(remote: true);
        var token = host.Token.GetOrCreate();

        var exchange = await host.Client.SendAsync(Remote($"/?token={Uri.EscapeDataString(token)}"));
        Assert.Equal(HttpStatusCode.SeeOther, exchange.StatusCode);
        Assert.Equal("/", exchange.Headers.Location?.OriginalString);
        Assert.Equal("no-referrer", exchange.Headers.GetValues("Referrer-Policy").Single());
        var setCookie = exchange.Headers.GetValues("Set-Cookie").Single();
        Assert.StartsWith($"{RemoteAccess.CookieName}=", setCookie);
        Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", setCookie, StringComparison.OrdinalIgnoreCase);

        // The other query parameters survive the redirect.
        var withQuery = await host.Client.SendAsync(Remote($"/health?a=1&token={Uri.EscapeDataString(token)}"));
        Assert.Equal("/health?a=1", withQuery.Headers.Location?.OriginalString);

        var cookie = setCookie.Split(';')[0];
        var page = Remote("/");
        page.Headers.Add("Cookie", cookie);
        var index = await host.Client.SendAsync(page);
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Contains("<title>", await index.Content.ReadAsStringAsync());

        var api = Remote("/jobs");
        api.Headers.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(api)).StatusCode);

        var bad = await host.Client.SendAsync(Remote("/?token=wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.False(bad.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task Rotation_invalidates_the_old_token_without_a_restart()
    {
        using var host = new Host(remote: true);
        var old = host.Token.GetOrCreate();
        // A rotation from another process (the CLI) writes the file the server reads.
        var fresh = new RemoteToken(Path.GetDirectoryName(host.Token.FilePath)!).Rotate();

        Assert.NotEqual(old, fresh);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(Remote("/health", old))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(Remote("/health", fresh))).StatusCode);
    }

    [Fact]
    public void Token_file_is_created_once_and_rotated()
    {
        using var dir = new TempDir();
        var store = new RemoteToken(dir.Path);
        Assert.False(store.Matches("anything"));

        var token = store.GetOrCreate();
        Assert.True(File.Exists(Path.Combine(dir.Path, RemoteToken.FileName)));
        Assert.Equal(43, token.Length); // 32 bytes, base64url without padding
        Assert.Matches("^[A-Za-z0-9_-]+$", token);
        Assert.Equal(token, store.GetOrCreate());
        Assert.Equal(token, new RemoteToken(dir.Path).GetOrCreate());
        Assert.True(store.Matches(token));
        Assert.False(store.Matches(token + "x"));
        Assert.False(store.Matches(""));
        Assert.False(store.Matches(null));

        var rotated = store.Rotate();
        Assert.NotEqual(token, rotated);
        Assert.False(store.Matches(token));
        Assert.True(store.Matches(rotated));
        Assert.Equal(rotated, File.ReadAllText(store.FilePath));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.FilePath));
    }

    [Theory]
    [InlineData("0.0.0.0:5317", "0.0.0.0", 5317)]
    [InlineData("*:6000", "0.0.0.0", 6000)]
    [InlineData("[::]:5317", "::", 5317)]
    [InlineData("100.64.0.5:5317", "100.64.0.5", 5317)]
    [InlineData("http://192.168.1.2:8080/", "192.168.1.2", 8080)]
    public void Parses_the_listen_address(string value, string address, int port)
    {
        var endpoint = RemoteAccess.ParseListen(value);
        Assert.Equal(IPAddress.Parse(address), endpoint.Address);
        Assert.Equal(port, endpoint.Port);
    }

    [Theory]
    [InlineData("myhost:5317")]
    [InlineData("0.0.0.0")]
    [InlineData("0.0.0.0:99999")]
    public void Refuses_a_bad_listen_address(string value) =>
        Assert.Throws<InvalidOperationException>(() => RemoteAccess.ParseListen(value));

    [Fact]
    public void A_wildcard_on_the_loopback_port_replaces_the_loopback_endpoint()
    {
        Assert.Equal([new IPEndPoint(IPAddress.Loopback, 5317)], RemoteAccess.Endpoints(5317, null));
        Assert.Equal([new IPEndPoint(IPAddress.Any, 5317)], RemoteAccess.Endpoints(5317, "0.0.0.0:5317"));
        Assert.Equal([new IPEndPoint(IPAddress.Loopback, 5317), new IPEndPoint(IPAddress.Any, 6000)], RemoteAccess.Endpoints(5317, "0.0.0.0:6000"));
        Assert.Equal([new IPEndPoint(IPAddress.Loopback, 5317), new IPEndPoint(IPAddress.Parse("100.64.0.5"), 5317)],
            RemoteAccess.Endpoints(5317, "100.64.0.5:5317"));
    }

    [Fact]
    public async Task Cli_remote_token_prints_and_rotates_the_token()
    {
        using var dir = new TempDir();
        var first = new StringWriter();
        Assert.Equal(0, await new CliRunner(first, new StringWriter()) { DataDirectory = dir.Path }.RunAsync(["remote", "token"], CancellationToken.None));
        var token = first.ToString().Trim();
        Assert.Equal(token, File.ReadAllText(Path.Combine(dir.Path, RemoteToken.FileName)));

        var again = new StringWriter();
        await new CliRunner(again, new StringWriter()) { DataDirectory = dir.Path }.RunAsync(["remote", "token"], CancellationToken.None);
        Assert.Equal(token, again.ToString().Trim());

        var rotated = new StringWriter();
        await new CliRunner(rotated, new StringWriter()) { DataDirectory = dir.Path }.RunAsync(["remote", "token", "--rotate"], CancellationToken.None);
        Assert.NotEqual(token, rotated.ToString().Trim());

        var stderr = new StringWriter();
        Assert.Equal(2, await new CliRunner(new StringWriter(), stderr) { DataDirectory = dir.Path }.RunAsync(["remote"], CancellationToken.None));
    }

    [Fact]
    public async Task Client_sends_the_token_as_bearer()
    {
        AuthenticationHeaderValue? seen = null;
        var handler = new StubHandler(req =>
        {
            seen = req.Headers.Authorization;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok","version":"1","pid":1,"workingSet":1}""") };
        });
        using var client = new CapatazClient(new Uri("http://capataz.tailnet:5317/"), handler, " secret ");
        await client.TryHealthAsync(CancellationToken.None);
        Assert.Equal("Bearer", seen?.Scheme);
        Assert.Equal("secret", seen?.Parameter);

        seen = null;
        using var plain = new CapatazClient(new Uri("http://127.0.0.1:5317/"), handler);
        await plain.TryHealthAsync(CancellationToken.None);
        Assert.Null(seen);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fn(request));
    }
}
