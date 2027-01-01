using System.Net;
using System.Net.Http.Headers;
using Capataz.Cli;
using Capataz.Core.Config;
using Capataz.Core.Persistence;
using Capataz.Server;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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

        public Host(bool remote, bool a2a = false)
        {
            if (remote)
                _root.Settings["Capataz:Remote:Listen"] = "0.0.0.0:5317";
            if (a2a)
                _root.Settings["Capataz:A2A:Enabled"] = "true";
            _factory = _root.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter, RemoteIpStartupFilter>()));
            Client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        }

        public HttpClient Client { get; }
        public RemoteToken Token => _factory.Services.GetRequiredService<RemoteToken>();
        public RemoteGrants Grants => _factory.Services.GetRequiredService<RemoteGrants>();
        public AuditLog Audit => _factory.Services.GetRequiredService<AuditLog>();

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
    public async Task Too_many_changes_or_wrong_tokens_are_429_and_the_sensitive_ones_are_recorded()
    {
        using var host = new Host(remote: true);
        var token = host.Token.GetOrCreate();
        const string name = "capataz.tailnet:5317";
        Task<HttpResponseMessage> Discard(string? bearer) =>
            host.Client.SendAsync(Post("/jobs/nope/discard", host: name, remoteIp: "100.64.0.7", bearer: bearer));

        for (var i = 0; i < RemoteLimiter.FailuresPerMinute; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Discard("wrong")).StatusCode);
        var blocked = await Discard("wrong");
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.InRange(blocked.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);

        // The right token still passes, until its own limit; reading has none.
        for (var i = 0; i < RemoteLimiter.WritesPerAddress; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await Discard(token)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Discard(token)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(Remote("/health", token))).StatusCode);

        var entries = host.Audit.Last(1000);
        Assert.Equal(RemoteLimiter.FailuresPerMinute + 1 + RemoteLimiter.WritesPerAddress, entries.Count);
        Assert.All(entries, e => Assert.Equal(("job.discard", "nope", "100.64.0.7", "refused"), (e.Action, e.Target, e.Origin, e.Result)));
        Assert.Null(entries[0].Token);
        Assert.Equal(AuditLog.TokenId(token), entries[^1].Token);
        Assert.DoesNotContain(token, File.ReadAllText(host.Audit.FilePath));
    }

    [Fact]
    public void The_limit_opens_again_after_the_window()
    {
        var time = new ClaudeUsageTests.ManualTime(UsageEnv.Utc(2026, 12, 31, 10));
        var limiter = new RemoteLimiter(time);

        Assert.Null(limiter.Take("a", 1));
        time.Now += TimeSpan.FromSeconds(20);
        Assert.Equal(TimeSpan.FromSeconds(40), limiter.Take("a", 1));
        Assert.Null(limiter.Take("b", 1));
        time.Now += TimeSpan.FromSeconds(40);
        Assert.Null(limiter.Take("a", 1));
    }

    [Fact]
    public void An_open_connection_is_cut_when_its_token_is_rotated()
    {
        using var dir = new TempDir();
        var store = new RemoteToken(dir.Path);
        var token = store.GetOrCreate();
        var time = new TickTime();
        var grants = new RemoteGrants(dir.Path, store, time);
        using var aborted = new CancellationTokenSource();
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpRequestLifetimeFeature>(new Lifetime(aborted));

        using var watch = RemoteAccess.AbortWhenRevoked(context, grants, token, time);
        time.Tick!();
        Assert.False(aborted.IsCancellationRequested);

        store.Rotate();
        time.Tick!();
        Assert.True(aborted.IsCancellationRequested);
    }

    [Fact]
    public void Tokens_and_sessions_expire_and_end_with_the_token_they_came_from()
    {
        using var dir = new TempDir();
        var time = new ClaudeUsageTests.ManualTime(UsageEnv.Utc(2026, 12, 31, 10));
        var main = new RemoteToken(dir.Path);
        var grants = new RemoteGrants(dir.Path, main, time);
        // The CLI, in another process.
        var cli = new RemoteGrants(dir.Path, main, time);

        var (phone, phoneGrant) = cli.AddToken("phone", 10);
        var fromPhone = grants.OpenSession(phone, "100.64.0.7", null)!.Value;
        var fromMain = grants.OpenSession(main.GetOrCreate(), "100.64.0.8", null)!.Value;
        Assert.Equal(phoneGrant.ExpiresAt, fromPhone.Grant.ExpiresAt); // not the 30 days of a session
        Assert.Null(grants.OpenSession(fromPhone.Secret, null, null));
        Assert.All([phone, fromPhone.Secret, fromMain.Secret], s => Assert.True(grants.Accepts(s)));
        Assert.DoesNotContain(phone, File.ReadAllText(grants.FilePath));

        // The same browser logging in again keeps one session.
        var again = grants.OpenSession(main.GetOrCreate(), "100.64.0.8", fromMain.Secret)!.Value;
        Assert.False(grants.Accepts(fromMain.Secret));
        Assert.Equal([phoneGrant.Id, fromPhone.Grant.Id, again.Grant.Id], cli.List().Select(g => g.Id));

        Assert.Equal(phoneGrant, cli.Revoke(phoneGrant.Id));
        Assert.Null(cli.Revoke(phoneGrant.Id));
        Assert.False(grants.Accepts(phone));
        Assert.False(grants.Accepts(fromPhone.Secret));
        main.Rotate();
        Assert.False(grants.Accepts(again.Secret));

        var (brief, _) = grants.AddToken("brief", 1);
        time.Now += TimeSpan.FromDays(1);
        Assert.False(grants.Accepts(brief));
        Assert.Empty(grants.List());
    }

    [Fact]
    public async Task Accesses_are_listed_and_revoked_only_from_the_server_machine()
    {
        using var host = new Host(remote: true);
        var (secret, grant) = host.Grants.AddToken("phone", 30);
        HttpRequestMessage Ask(HttpMethod method, string path, bool local)
        {
            var request = Remote(path, local ? null : secret, local ? "localhost:5317" : "capataz.tailnet:5317");
            request.Method = method;
            if (local)
            {
                request.Headers.Remove(RemoteIpHeader);
                request.Headers.Add(RemoteIpHeader, "127.0.0.1");
            }
            return request;
        }

        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(Remote("/jobs", secret))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.SendAsync(Ask(HttpMethod.Get, "/remote/access", local: false))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await host.Client.SendAsync(Ask(HttpMethod.Delete, $"/remote/access/{grant.Id}", local: false))).StatusCode);

        var view = await (await host.Client.SendAsync(Ask(HttpMethod.Get, "/remote/access", local: true))).Content.ReadAsStringAsync();
        Assert.Contains(grant.Id, view);
        Assert.Contains("\"token.revoke\"", view); // the refused one
        Assert.DoesNotContain(grant.Hash, view);

        Assert.Equal(HttpStatusCode.NoContent,
            (await host.Client.SendAsync(Ask(HttpMethod.Delete, $"/remote/access/{grant.Id}", local: true))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(Remote("/jobs", secret))).StatusCode);
        Assert.Equal(["refused", "done"], host.Audit.Last(10).Where(e => e.Target == grant.Id).Select(e => e.Result));
    }

    private sealed class Lifetime(CancellationTokenSource source) : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; } = source.Token;
        public void Abort() => source.Cancel();
    }

    /// <summary>Its timers only run when the test says.</summary>
    private sealed class TickTime : TimeProvider
    {
        public Action? Tick { get; private set; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Tick = () => callback(state);
            return base.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    [Fact]
    public async Task The_a2a_agent_card_needs_no_token_but_the_tasks_do()
    {
        using var host = new Host(remote: true, a2a: true);
        host.Token.GetOrCreate();

        var card = await host.Client.SendAsync(Remote("/.well-known/agent-card.json"));
        Assert.Equal(HttpStatusCode.OK, card.StatusCode);
        Assert.Contains("httpAuthSecurityScheme", await card.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(Remote("/.well-known/agent.json"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(Remote("/a2a/tasks/x"))).StatusCode);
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
    [Trait("Category", "Slow")]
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

    private static HttpRequestMessage Post(
        string path, string? secFetchSite = null, string? origin = null, string host = "localhost", string? remoteIp = null,
        string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Host = host;
        if (remoteIp is not null)
            request.Headers.Add(RemoteIpHeader, remoteIp);
        if (secFetchSite is not null)
            request.Headers.Add("Sec-Fetch-Site", secFetchSite);
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    [Theory]
    [InlineData("/admin/stop")]
    [InlineData("/jobs/nope/merge")]
    [InlineData("/jobs/nope/discard")]
    public async Task Cross_site_post_to_loopback_is_forbidden_before_reaching_the_endpoint(string path)
    {
        using var host = new Host(remote: false);

        var site = await host.Client.SendAsync(Post(path, secFetchSite: "cross-site"));
        var sameSite = await host.Client.SendAsync(Post(path, secFetchSite: "same-site"));
        // No Sec-Fetch-Site (HTTP from another machine, older browsers): the Origin decides.
        var foreign = await host.Client.SendAsync(Post(path, origin: "http://evil.example.com"));
        var nullOrigin = await host.Client.SendAsync(Post(path, origin: "null"));

        Assert.Equal(HttpStatusCode.Forbidden, site.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, sameSite.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, nullOrigin.StatusCode);
        Assert.Contains("outro site", await foreign.Content.ReadAsStringAsync());
        // The server is still up.
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/health")).StatusCode);
    }

    [Theory]
    [InlineData("/jobs/nope/merge")]
    [InlineData("/jobs/nope/discard")]
    [Trait("Category", "Slow")]
    public async Task Post_without_browser_headers_or_from_the_same_origin_reaches_the_endpoint(string path)
    {
        using var host = new Host(remote: false);

        // CLI, MCP and scripts send neither Sec-Fetch-Site nor Origin.
        var bare = await host.Client.SendAsync(Post(path));
        var sameOrigin = await host.Client.SendAsync(Post(path, secFetchSite: "same-origin"));
        var none = await host.Client.SendAsync(Post(path, secFetchSite: "none"));
        var origin = await host.Client.SendAsync(Post(path, origin: "http://localhost"));
        var originWithPort = await host.Client.SendAsync(Post(path, origin: "http://localhost:5317", host: "localhost:5317"));

        foreach (var response in new[] { bare, sameOrigin, none, origin, originWithPort })
            Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Origin_with_another_port_or_host_is_cross_site()
    {
        using var host = new Host(remote: false);

        var port = await host.Client.SendAsync(Post("/jobs/nope/merge", origin: "http://localhost:9999", host: "localhost:5317"));
        var scheme = await host.Client.SendAsync(Post("/jobs/nope/merge", origin: "https://localhost:5317", host: "localhost:5317"));
        var name = await host.Client.SendAsync(Post("/jobs/nope/merge", origin: "http://127.0.0.1:5317", host: "localhost:5317"));

        Assert.Equal(HttpStatusCode.Forbidden, port.StatusCode);
        // The scheme is not part of the comparison: only host and port are.
        Assert.NotEqual(HttpStatusCode.Forbidden, scheme.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, name.StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Remote_post_with_the_token_needs_a_same_origin_too()
    {
        using var host = new Host(remote: true);
        var token = host.Token.GetOrCreate();
        const string remoteHost = "capataz.tailnet:5317";

        // Over plain HTTP the browser sends no Sec-Fetch-Site; the cookie or token alone is not enough for a foreign page.
        var foreign = await host.Client.SendAsync(Post(
            "/jobs/nope/merge", origin: "http://evil.example.com", host: remoteHost, remoteIp: "100.64.0.7", bearer: token));
        var own = await host.Client.SendAsync(Post(
            "/jobs/nope/merge", origin: "http://capataz.tailnet:5317", host: remoteHost, remoteIp: "100.64.0.7", bearer: token));
        var cli = await host.Client.SendAsync(Post("/jobs/nope/merge", host: remoteHost, remoteIp: "100.64.0.7", bearer: token));
        var noToken = await host.Client.SendAsync(Post("/jobs/nope/merge", host: remoteHost, remoteIp: "100.64.0.7"));

        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, own.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, own.StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, cli.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, cli.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Without_remote_mode_other_machines_are_refused_even_with_a_token()
    {
        using var host = new Host(remote: false);
        var token = host.Token.GetOrCreate();

        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await host.Client.SendAsync(Remote("/health", token))).StatusCode);
        Assert.Equal(HttpStatusCode.MisdirectedRequest, (await host.Client.SendAsync(Remote("/health", token, host: "localhost:5317"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    [Trait("Category", "Slow")]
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
    [Trait("Category", "Slow")]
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

        var log = new StringWriter();
        await new CliRunner(log, new StringWriter()) { DataDirectory = dir.Path }.RunAsync(["remote", "log"], CancellationToken.None);
        Assert.Contains("token.rotate", log.ToString());
        Assert.DoesNotContain(rotated.ToString().Trim(), File.ReadAllText(Path.Combine(dir.Path, AuditLog.FileName)));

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
