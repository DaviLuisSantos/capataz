using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>GET /usage and POST /usage/meters/test through the real HTTP pipeline.</summary>
public class UsageEndpointsTests
{
    private const string Key = "sk-usage-very-secret";
    private const string KeyVariable = "METER_TEST_KEY";

    /// <summary>The TestServer has no remote address; requests carrying X-Test-Local pretend to come from loopback.</summary>
    private sealed class LocalStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nxt) =>
            {
                if (context.Request.Headers.ContainsKey("X-Test-Local"))
                    context.Connection.RemoteIpAddress = IPAddress.Loopback;
                await nxt();
            });
            next(app);
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class Host : IDisposable
    {
        private readonly CapatazFactory _root = new();
        private readonly WebApplicationFactory<Program> _factory;

        public Host(Func<HttpRequestMessage, HttpResponseMessage>? respond = null, Action<IServiceCollection>? configureServices = null)
        {
            _factory = _root.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            {
                services.AddSingleton<IStartupFilter, LocalStartupFilter>();
                if (respond is not null)
                    services.AddSingleton(new UsageMeters(new UsageOptions(), _root.DataDirectory, TimeProvider.System,
                        new StubHandler(respond), name => name == KeyVariable ? Key : null));
                configureServices?.Invoke(services);
            }));
            Client = _factory.CreateClient();
        }

        public HttpClient Client { get; }

        public Task<HttpResponseMessage> TestMeterAsync(object? body, bool local = true, string? site = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/usage/meters/test");
            if (local)
                request.Headers.Add("X-Test-Local", "1");
            if (site is not null)
                request.Headers.Add("Sec-Fetch-Site", site);
            if (body is not null)
                request.Content = JsonContent.Create(body);
            return Client.SendAsync(request);
        }

        public void Dispose()
        {
            Client.Dispose();
            _factory.Dispose();
            _root.Dispose();
        }
    }

    private static object Request() => new
    {
        name = "Meu plano",
        meter = new { url = "https://meter.test/usage", apiKeyVariable = KeyVariable, usedPercentPath = "used" },
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    [Fact]
    public async Task Usage_AnswersWhileAReaderIsStuck()
    {
        var stuck = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new Host(configureServices: services =>
        {
            services.AddSingleton(new ClaudeUsageReader(_ => stuck.Task, TimeProvider.System));
            services.AddSingleton(new CodexUsageReader(_ => stuck.Task, TimeProvider.System));
        });

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var response = await host.Client.GetAsync("/usage", timeout.Token);

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var entries = await response.Content.ReadFromJsonAsync<List<UsageEntry>>(CapatazJson.Options);
            Assert.NotNull(entries);
            var claude = Assert.Single(entries, e => e.Id == "claude");
            Assert.True(claude.Checking);
            Assert.True(Assert.Single(entries, e => e.Id == "codex").Checking);
        }
        finally
        {
            stuck.TrySetResult("");
        }
    }

    [Theory]
    [InlineData("/claude/usage")]
    [InlineData("/codex/usage")]
    [InlineData("/antigravity/usage")]
    [InlineData("/free/usage")]
    public async Task OldUsageRoutes_StillAnswer(string path)
    {
        using var host = new Host();

        var response = await host.Client.GetAsync(path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task MeterTest_FromLoopback_ReturnsTheReading()
    {
        string? sent = null;
        using var host = new Host(request =>
        {
            sent = request.Headers.Authorization?.ToString();
            return Json(HttpStatusCode.OK, $$"""{ "used": 42, "echo": "{{Key}}" }""");
        });

        var response = await host.TestMeterAsync(Request(), site: "same-origin");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        var entry = JsonSerializer.Deserialize<UsageEntry>(text, CapatazJson.Options)!;
        Assert.Equal("meter-meu-plano", entry.Id);
        Assert.Equal("Meu plano", entry.Name);
        Assert.Equal(42, Assert.Single(entry.Windows).UsedPercent);
        Assert.Null(entry.Error);
        Assert.Equal($"Bearer {Key}", sent);
        Assert.DoesNotContain(Key, text);
    }

    [Fact]
    public async Task MeterTest_AFailedReading_ComesInTheError_WithoutTheKey()
    {
        using var host = new Host(_ => Json(HttpStatusCode.Unauthorized, $"invalid key {Key}"));

        var response = await host.TestMeterAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Equal("O servidor respondeu HTTP 401.", JsonSerializer.Deserialize<UsageEntry>(text, CapatazJson.Options)!.Error);
        Assert.DoesNotContain(Key, text);
    }

    [Fact]
    public async Task MeterTest_AnExceptionThatQuotesTheKey_DoesNotLeakIt()
    {
        using var host = new Host(_ => throw new HttpRequestException($"failed with {Key}"));

        var response = await host.TestMeterAsync(Request());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain(Key, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task MeterTest_OutsideLoopback_IsForbidden()
    {
        var called = false;
        using var host = new Host(_ =>
        {
            called = true;
            return Json(HttpStatusCode.OK, "{}");
        });

        var response = await host.TestMeterAsync(Request(), local: false);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(called);
    }

    [Theory]
    [InlineData("cross-site")]
    [InlineData("same-site")]
    public async Task MeterTest_FromAnotherSite_IsForbidden(string site)
    {
        var called = false;
        using var host = new Host(_ =>
        {
            called = true;
            return Json(HttpStatusCode.OK, "{}");
        });

        var response = await host.TestMeterAsync(Request(), site: site);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(called);
    }

    [Fact]
    public async Task MeterTest_FromAForeignOriginWithoutSecFetchSite_IsForbidden()
    {
        var called = false;
        using var host = new Host(_ =>
        {
            called = true;
            return Json(HttpStatusCode.OK, "{}");
        });
        var request = new HttpRequestMessage(HttpMethod.Post, "/usage/meters/test") { Content = JsonContent.Create(Request()) };
        request.Headers.Add("X-Test-Local", "1");
        request.Headers.Add("Origin", "http://evil.example.com");

        var response = await host.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(called);
    }

    [Fact]
    public async Task MeterTest_WithoutABodyOrAMeter_IsABadRequest()
    {
        using var host = new Host();

        Assert.Equal(HttpStatusCode.BadRequest, (await host.TestMeterAsync(null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.TestMeterAsync(new { name = "x" })).StatusCode);
    }
}
