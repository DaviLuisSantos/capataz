using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Core.Processes;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Skips itself on a machine without Edge or Chrome, or without the Node that serves the test page.</summary>
public sealed class BrowserFactAttribute : FactAttribute
{
    public BrowserFactAttribute()
    {
        if (new BrowserCheckRunner(Options.Create(new CapatazOptions())).FindBrowser() is null)
            Skip = "No Edge or Chrome on this machine.";
        else if (ExecutableResolver.Resolve("node") is null)
            Skip = "Node is needed to serve the test page.";
    }
}

public class BrowserCheckTests
{
    [Fact]
    public void Console_errors_exceptions_and_failed_requests_become_problems()
    {
        var events = new BrowserPageEvents();
        void Send(string method, string json) => events.Handle(method, JsonDocument.Parse(json).RootElement.Clone());

        Send("Runtime.consoleAPICalled", """{"type":"log","args":[{"type":"string","value":"hello"}]}""");
        Send("Runtime.consoleAPICalled", """{"type":"error","args":[{"type":"string","value":"boom"},{"type":"number","value":2}]}""");
        Send("Runtime.exceptionThrown", """{"exceptionDetails":{"text":"Uncaught","exception":{"description":"TypeError: x is not a function"}}}""");
        Send("Network.requestWillBeSent", """{"requestId":"1","request":{"url":"http://localhost:1/a.png"}}""");
        Send("Network.responseReceived", """{"requestId":"1","response":{"status":404,"url":"http://localhost:1/a.png"}}""");
        Send("Network.responseReceived", """{"requestId":"9","response":{"status":404,"url":"http://localhost:1/favicon.ico"}}""");
        Send("Network.requestWillBeSent", """{"requestId":"2","request":{"url":"http://localhost:2/api"}}""");
        Send("Network.loadingFailed", """{"requestId":"2","errorText":"net::ERR_CONNECTION_REFUSED","canceled":false}""");
        Send("Network.loadingFailed", """{"requestId":"1","errorText":"net::ERR_ABORTED","canceled":true}""");

        Assert.Equal(
            [
                new BrowserProblem("console", "boom 2"),
                new BrowserProblem("exception", "TypeError: x is not a function"),
                new BrowserProblem("http", "404 http://localhost:1/a.png"),
                new BrowserProblem("network", "net::ERR_CONNECTION_REFUSED http://localhost:2/api"),
            ],
            events.Problems);
    }

    [Theory]
    [InlineData(true, "npm run dev", true)]
    [InlineData(false, "npm run dev", false)]
    [InlineData(true, null, false)]
    public async Task A_code_job_has_the_browser_stage_only_when_it_is_on_and_the_repository_has_a_preview(bool enabled, string? preview, bool expected)
    {
        var options = new CapatazOptions { BrowserChecks = new BrowserCheckOptions { Enabled = enabled } };
        var repo = new RepoConfig(null, null, null, PreviewCommand: preview, PreviewUrl: "http://localhost:{port}");

        var stages = await new KindStageSource(Options.Create(options)).StagesAsync(
            new KindRegistry().Resolve(JobKinds.Code, repo), repo, (_, _) => Task.FromResult<string?>(null), CancellationToken.None);

        if (expected)
        {
            var stage = Assert.Single(stages);
            Assert.Equal((CheckStage.BrowserParse, "integration", false), (stage.Parse, stage.When, stage.Blocking));
        }
        else
        {
            Assert.Empty(stages);
        }
    }

    [Fact]
    public void Only_what_the_options_say_blocks_the_delivery()
    {
        static string Severity(string kind, string message, BrowserCheckOptions options) =>
            BrowserCheckStep.Finding(new BrowserProblem(kind, message), "home", options).Severity;
        var strict = new BrowserCheckOptions { FailOnConsoleError = true, FailOnHttp5xx = true };

        Assert.Equal("warning", Severity("console", "boom", new BrowserCheckOptions()));
        Assert.Equal("warning", Severity("http", "500 http://localhost:1/", new BrowserCheckOptions()));
        Assert.Equal("blocking", Severity("exception", "boom", strict));
        Assert.Equal("blocking", Severity("http", "503 http://localhost:1/", strict));
        Assert.Equal("warning", Severity("http", "404 http://localhost:5000/", strict));
    }

    [Fact]
    public async Task A_preview_outside_this_machine_is_refused()
    {
        var runner = new BrowserCheckRunner(Options.Create(new CapatazOptions()));

        var report = await runner.RunAsync(".", "serve", "http://example.com:{port}", null, ".", CancellationToken.None);

        Assert.Empty(report.Pages);
        Assert.Contains("localhost", report.Failure);
    }

    [BrowserFact]
    [Trait("Category", "Slow")]
    public async Task A_real_browser_takes_the_screenshot_and_sees_the_console_error_and_the_missing_file()
    {
        using var site = new TempDir("capataz-site");
        using var shots = new TempDir("capataz-shots");
        await File.WriteAllTextAsync(Path.Combine(site.Path, "server.js"), """
            require('http').createServer((request, response) => {
              if (request.url !== '/') { response.writeHead(404); return response.end('no'); }
              response.writeHead(200, { 'content-type': 'text/html' });
              response.end('<!doctype html><h1>Hi</h1><img src="/missing.png"><script>console.error("boom")</script>');
            }).listen(Number(process.argv[2]), '127.0.0.1');
            """);

        var report = await new BrowserCheckRunner(Options.Create(new CapatazOptions()))
            .RunAsync(site.Path, "node server.js {port}", "http://127.0.0.1:{port}/", null, shots.Path, CancellationToken.None);

        Assert.Null(report.Failure);
        var page = Assert.Single(report.Pages);
        var png = await File.ReadAllBytesAsync(page.Screenshot!);
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png.Take(4));
        Assert.Contains(page.Problems, p => p.Kind == "console" && p.Message == "boom");
        Assert.Contains(page.Problems, p => p.Kind == "http" && p.Message.EndsWith("/missing.png", StringComparison.Ordinal));
    }
}
