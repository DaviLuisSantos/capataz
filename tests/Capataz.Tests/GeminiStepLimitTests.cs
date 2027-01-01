using System.Net;
using System.Text;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Budget;
using Capataz.Core.Orchestration;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class GeminiStepLimitTests
{
    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    [Fact]
    public async Task Identical_no_op_edits_stop_only_the_pilot_and_a_sibling_can_finish()
    {
        using var dir = new TempDir();
        var job = Guid.NewGuid().ToString("N");
        var pauses = 0;
        using var scope = new FreeCallScope(dir.Path, job, new FreeCallOptions { Enabled = true, UnknownLimit = 8 },
            TimeProvider.System, _ => pauses++);
        var calls = 0;
        using var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            var reply = ++calls <= 4
                ? """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"write_file","args":{"path":"scene.tsx","content":"first edit"}}}]}}]}"""
                : """{"candidates":[{"content":{"parts":[{"text":"done"}]}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) });
        }));
        var worker = new GeminiWorker(Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true, ModelRotation = false } }),
            http, environment: _ => "key");
        var parser = new WorkerActivityParser(completedOnly: true);
        var trajectory = new TrajectoryTracker();
        using (FreeCallScope.EnterTask(job, "pilot"))
        {
            var result = await worker.RunAsync(dir.Path, "Edit scene", TimeSpan.FromSeconds(30), line =>
            {
                if (parser.Feed(line.Text) is { } call) trajectory.FeedActivity(call);
                return ValueTask.CompletedTask;
            }, scope.Token);
            Assert.True(result.LoopDetected, result.FailureReason);
            Assert.False(result.Cancelled);
            Assert.Equal(4, calls);
            Assert.Equal(1, trajectory.Summary().FileChanges);
            Assert.Equal(3, trajectory.Summary().CallsSinceFileChange);
        }
        using (FreeCallScope.EnterTask(job, "sibling"))
        {
            var result = await worker.RunAsync(dir.Path, "Review", TimeSpan.FromSeconds(30),
                _ => ValueTask.CompletedTask, scope.Token);
            Assert.Equal("done", result.FinalMessage);
        }
        Assert.Equal(0, pauses);
        Assert.False(scope.Paused);
        Assert.Equal("first edit", File.ReadAllText(Path.Combine(dir.Path, "scene.tsx")));
    }

    [Fact]
    public async Task At_the_cap_of_one_model_the_worker_goes_on_in_the_next()
    {
        using var dir = new TempDir();
        var settings = new CapatazOptions
        {
            Gemini = new GeminiOptions
            {
                Enabled = true, FreeTierOnly = true, Model = "gemini-4-hydrogen", FreeModels = ["gemini-4-hydrogen", "gemini-3.5-flash"],
            },
        };
        // One call left to the job in the first model.
        settings.Gemini.FreeLimits["gemini-4-hydrogen"] = new() { RequestsPerDay = 5 };
        settings.Gemini.FreeLimits["gemini-3.5-flash"] = new() { RequestsPerDay = 20 };
        var quota = Build.FreeQuotaTracker(Options.Create(settings));
        var pauses = 0;
        using var scope = new FreeCallScope(dir.Path, Guid.NewGuid().ToString("N"), new FreeCallOptions { Enabled = true }, TimeProvider.System, _ => pauses++);
        using var context = scope.Enter();
        var asked = new List<string>();
        using var http = new HttpClient(new StubHttpMessageHandler((request, _) =>
        {
            asked.Add(request.RequestUri!.AbsolutePath.Contains("hydrogen", StringComparison.Ordinal) ? "hydrogen" : "flash");
            var reply = asked.Count == 1
                ? """{"candidates":[{"content":{"parts":[{"functionCall":{"name":"write_file","args":{"path":"a.txt","content":"x"}}}]}}]}"""
                : """{"candidates":[{"content":{"parts":[{"text":"done"}]}}]}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply) });
        }));
        var worker = new GeminiWorker(Options.Create(settings), http, environment: _ => "key", freeQuota: quota);

        var result = await worker.RunAsync(dir.Path, "Edit", TimeSpan.FromSeconds(30), _ => ValueTask.CompletedTask, scope.Token);

        Assert.Equal("done", result.FinalMessage);
        Assert.Equal(["hydrogen", "flash"], asked);
        Assert.Equal(0, pauses);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task Work_done_before_the_turn_limit_is_committed_and_delivered_with_a_warning()
    {
        await using var h = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var turn = 0;
        // Writes one file, then keeps reading it (a different range each time) until the worker gives up.
        var http = new HttpClient(new StubHttpMessageHandler((_, _) =>
        {
            var call = turn++ == 0
                ? """{"name":"write_file","args":{"path":"partial.txt","content":"half done"}}"""
                : $$$"""{"name":"read_file","args":{"path":"partial.txt","start_line":{{{turn}}}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    $$$"""{"candidates":[{"content":{"parts":[{"functionCall":{{{call}}}}]}}]}""",
                    Encoding.UTF8, "application/json"),
            });
        }));
        var worker = new GeminiWorker(
            Options.Create(new CapatazOptions { Gemini = new GeminiOptions { Enabled = true } }),
            http, environment: _ => "key");
        var orchestrator = Build.TaskOrchestrator(h.Store, h.Hub, new WorkerRegistry([worker]), h.Worktrees,
            new Verifier(h.Worktrees), h.Paths, TimeProvider.System, NullLogger<TaskOrchestrator>.Instance);
        var id = Guid.NewGuid().ToString("N");
        await h.Store.AppendAsync(id, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, "change it", worker.Name, null, 60, "HEAD", repo.InitialCommit));

        await orchestrator.RunAsync(id, CancellationToken.None, CancellationToken.None);

        var events = await h.Store.ReadAsync(id);
        var committed = events.Single(e => e.Type == EventTypes.ChangesCommitted).GetPayload<ChangesCommitted>();
        Assert.Contains("partial.txt", committed.Files);
        var completed = events.Single(e => e.Type == EventTypes.TaskCompleted).GetPayload<TaskCompleted>();
        Assert.Equal(WorkerFailures.StepLimitWarning, completed.Warning);
    }
}
