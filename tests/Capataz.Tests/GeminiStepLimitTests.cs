using System.Net;
using System.Text;
using Capataz.Core;
using Capataz.Core.Events;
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
