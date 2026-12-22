using System.Net;
using System.Text;
using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class CommandPolicyTests
{
    private static readonly CommandPolicy Policy = new(["ffprobe", "npx hyperframes lint"]);

    [Theory]
    [InlineData("ffprobe -v error media/voice.wav", true)]
    [InlineData("npx hyperframes lint --json", true)]
    [InlineData("ffprobe -select_streams v:0 a.mp4", true)]
    [InlineData("ffprobes a.wav", false)]
    [InlineData("npx hyperframes render", false)]
    [InlineData("whoami", false)]
    public void Only_listed_prefixes_pass(string command, bool allowed) => Assert.Equal(allowed, Policy.Allows(command));

    [Theory]
    [InlineData("ffprobe a.wav | sh")]
    [InlineData("ffprobe a.wav > out.txt")]
    [InlineData("ffprobe a.wav; whoami")]
    [InlineData("ffprobe a.wav && whoami")]
    [InlineData("ffprobe (whoami)")]
    [InlineData("ffprobe $env:TOKEN")]
    [InlineData("ffprobe `whoami`")]
    [InlineData("ffprobe a.wav\nwhoami")]
    [InlineData("ffprobe ../secret.wav")]
    [InlineData("ffprobe media/../../secret.wav")]
    [InlineData("ffprobe \".\"./secret.wav")]
    [InlineData("ffprobe C:\\secret.wav")]
    [InlineData("ffprobe -i=/etc/passwd")]
    [InlineData("ffprobe ~/secret.wav")]
    [InlineData("ffprobe .\u2018\u2019./secret.wav")]
    [InlineData("ffprobe -o../secret.wav")]
    [InlineData("ffprobe -o/tmp/secret.wav")]
    [InlineData("ffprobe https://example.test/?q=1")]
    public void A_command_the_shell_would_extend_or_that_leaves_the_folder_is_refused_whatever_the_prefix(string command) =>
        Assert.False(Policy.Allows(command));

    private sealed class OneCommandHandler(string command) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            object part = Bodies.Count == 1
                ? new { functionCall = new { name = "run_command", args = new { command } } }
                : new { text = "done" };
            var answer = JsonSerializer.Serialize(new { candidates = new[] { new { content = new { parts = new[] { part } } } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(answer, Encoding.UTF8, "application/json"),
            };
        }
    }

    [Fact]
    public async Task Gemini_refuses_a_command_outside_the_list_without_starting_a_process()
    {
        using var dir = new TempDir("capataz-gemini-policy");
        var handler = new OneCommandHandler("New-Item made.txt");
        var worker = new GeminiWorker(
            Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } }),
            new HttpClient(handler), environment: _ => "key");

        await worker.RunAsync(dir.Path, "Measure it", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask,
            CancellationToken.None, new WorkerSettings(Commands: Policy));

        Assert.Contains("command not allowed", handler.Bodies[1]);
        Assert.False(File.Exists(Path.Combine(dir.Path, "made.txt")));
    }

    [Fact]
    public void Claude_arguments_do_not_change_with_a_policy() =>
        Assert.Equal(
            ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings()),
            ClaudeWorker.BuildArguments(new ClaudeWorkerOptions(), "/w", new WorkerSettings(Commands: Policy)));
}
