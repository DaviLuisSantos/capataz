using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class GeminiWorkerTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"candidates":[{"content":{"parts":[{"text":"done"}]}}]}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task The_second_round_continues_the_conversation_of_the_first()
    {
        using var dir = new TempDir("capataz-gemini-resume");
        var handler = new RecordingHandler();
        var worker = new GeminiWorker(
            Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } }),
            new HttpClient(handler), environment: _ => "key");
        var kept = new WorkerSettings(KeepSession: true);
        Task<WorkerResult> Run(string prompt, WorkerSettings settings) => worker.RunAsync(
            dir.Path, prompt, TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask, CancellationToken.None, settings);

        Assert.True(worker.CanResume(kept));
        var first = await Run("Fix the slug", kept);
        var second = await Run("The build failed", kept with { ResumeSession = first.SessionId });
        var unknown = await Run("The build failed", kept with { ResumeSession = "gone" });

        Assert.NotNull(first.SessionId);
        Assert.Equal(first.SessionId, second.SessionId);
        using var body = JsonDocument.Parse(handler.Bodies[1]);
        var contents = body.RootElement.GetProperty("contents");
        Assert.Equal(["user", "model", "user"], contents.EnumerateArray().Select(c => c.GetProperty("role").GetString()!).ToArray());
        Assert.Contains("Fix the slug", contents[0].GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal("The build failed", contents[2].GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.True(unknown.SessionUnusable);
        Assert.Equal(2, handler.Bodies.Count);
    }
}
