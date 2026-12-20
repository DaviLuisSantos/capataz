using System.Net;
using System.Text;
using Capataz.Core;
using Capataz.Core.Workers;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>Model rotation of <see cref="GeminiWorker"/> and the model of a chat.</summary>
public class GeminiRotationTests
{
    private sealed class RecordingHandler(Func<int, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Tried { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Tried.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(respond(Tried.Count));
        }
    }

    private const string OkBody = """{"candidates":[{"content":{"parts":[{"text":"hello"}]}}]}""";

    private static HttpResponseMessage Json(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    /// <summary>The first call gets the given answer, the next ones work.</summary>
    private static RecordingHandler FirstFails(HttpStatusCode status, string body = """{"error":{"message":"no"}}""") =>
        new(call => call == 1 ? Json(status, body) : Json(HttpStatusCode.OK, OkBody));

    private static Task<WorkerResult> RunAsync(RecordingHandler handler, bool rotation = true, WorkerSettings? settings = null)
    {
        var options = Options.Create(new CapatazOptions
        {
            Gemini = new GeminiOptions { Enabled = true, ModelRotation = rotation },
        });
        var worker = new GeminiWorker(options, new HttpClient(handler), environment: _ => "test-key");
        return worker.RunAsync(".", "hi", TimeSpan.FromSeconds(5), _ => ValueTask.CompletedTask, CancellationToken.None,
            settings);
    }

    [Fact]
    public async Task A_model_that_is_down_is_replaced_by_the_next_one_without_FreeTierOnly()
    {
        var handler = FirstFails(HttpStatusCode.ServiceUnavailable);

        var result = await RunAsync(handler);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello", result.FinalMessage);
        Assert.Equal(2, handler.Tried.Count);
        Assert.Contains("gemini-4-hydrogen", handler.Tried[0]);
        Assert.Contains("gemini-3.8-flash", handler.Tried[1]);
    }

    [Fact]
    public async Task A_bad_key_does_not_rotate()
    {
        var handler = FirstFails(HttpStatusCode.Unauthorized);

        var result = await RunAsync(handler);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("401", result.FailureReason);
        Assert.Single(handler.Tried);
    }

    [Fact]
    public async Task An_answer_without_candidates_rotates()
    {
        var handler = FirstFails(HttpStatusCode.OK, "{}");

        var result = await RunAsync(handler);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello", result.FinalMessage);
        Assert.Equal(2, handler.Tried.Count);
    }

    [Fact]
    public async Task Without_ModelRotation_the_first_error_ends_the_run()
    {
        var handler = FirstFails(HttpStatusCode.ServiceUnavailable);

        var result = await RunAsync(handler, rotation: false);

        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("503", result.FailureReason);
        Assert.Single(handler.Tried);
    }

    [Theory]
    [InlineData(null, "gemini-3.5-flash-lite")]
    [InlineData("gemini-3.8-flash", "gemini-3.8-flash")]
    public async Task A_chat_uses_the_chat_model_unless_one_is_asked_for(string? asked, string called)
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, OkBody));

        await RunAsync(handler, settings: new WorkerSettings(Model: asked, ChatMode: true));

        Assert.EndsWith($"/models/{called}:generateContent", Assert.Single(handler.Tried));
    }
}
