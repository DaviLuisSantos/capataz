using System.Net;
using System.Text;
using Capataz.Core;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;
using Xunit;

namespace Capataz.Tests;

public sealed class RoutingWorkerEffortTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"ok\"}]}}]}", Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task<string?> RunAsync(string? effort)
    {
        var handler = new CaptureHandler();
        var worker = new GeminiWorker(
            Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } }),
            new HttpClient(handler), environment: _ => "key");
        await worker.RunAsync(Path.GetTempPath(), "x", TimeSpan.FromSeconds(5), _ => ValueTask.CompletedTask,
            CancellationToken.None, new WorkerSettings(Effort: effort));
        return handler.Body;
    }

    [Theory]
    [InlineData("none", "minimal")]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    [InlineData("xhigh", "high")]
    public async Task Gemini_sends_thinking_level_from_effort(string effort, string level)
    {
        var body = await RunAsync(effort);
        Assert.Contains($"\"thinkingLevel\":\"{level}\"", body);
    }

    [Fact]
    public async Task Gemini_without_effort_omits_thinking_config()
    {
        var body = await RunAsync(null);
        Assert.DoesNotContain("thinkingConfig", body);
    }
}
