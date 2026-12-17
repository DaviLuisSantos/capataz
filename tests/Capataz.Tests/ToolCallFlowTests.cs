using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Streaming;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

/// <summary>The publishers feed the recorder: the worker of a task and the lead of a job end up in the activity log and on the hub.</summary>
public sealed class ToolCallFlowTests
{
    private static string Start(string id, string file) =>
        $$$"""{"type":"tool_call","callId":"{{{id}}}","tool":"read","input":{"file_path":"{{{file}}}"}}""";

    private static string End(string id) =>
        $$"""{"type":"tool_result","callId":"{{id}}","status":"completed"}""";

    /// <summary>Sends <paramref name="lines"/> as stdout, then finishes with exit 0 or waits until it is cancelled.</summary>
    private sealed class ScriptedWorker(string[] lines, bool hang = false) : IWorker
    {
        public string Name => "scripted";
        public TaskCompletionSource Sent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            foreach (var line in lines)
                await onProgress(new OutputLine(OutputStream.StdOut, line));
            Sent.TrySetResult();
            if (hang)
                await Task.Delay(Timeout.Infinite, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(workingDirectory, "scripted.txt"), "done", cancellationToken);
            return new WorkerResult(0, null, "done", false, false, TimeSpan.FromMilliseconds(5));
        }
    }

    private sealed class LinesLead(params string[] lines) : ILead
    {
        public string Name => "lines-lead";

        public async Task<LeadResult> PlanAsync(LeadRequest request, CancellationToken ct)
        {
            if (request.OnLine is { } onLine)
                foreach (var line in lines)
                    await onLine(line);
            var plan = new Plan([new Subtask("main", "Title", "Do it", [], [], "done", "fake")]);
            return new LeadResult(plan, null, new LeadUsage(null, null, 0, null, false));
        }
    }

    private static TaskOrchestrator Orchestrator(CoreHarness h, IWorker worker, ToolCallRecorder recorder) =>
        Build.TaskOrchestrator(h.Store, h.Hub, new WorkerRegistry([worker]), h.Worktrees, new Verifier(h.Worktrees), h.Paths,
            TimeProvider.System, NullLogger<TaskOrchestrator>.Instance, recorder: recorder);

    private static async Task<string> CreateTaskAsync(CoreHarness h, TempGitRepo repo, string jobId, string subtaskId, string worker)
    {
        var id = Guid.NewGuid().ToString("N");
        await h.Store.AppendAsync(id, EventTypes.TaskCreated,
            new TaskCreated(repo.Path, "change it", worker, null, 60, "HEAD", repo.InitialCommit),
            new EventScope(jobId, subtaskId), CancellationToken.None);
        return id;
    }

    [Fact]
    public async Task A_task_run_records_the_calls_in_the_file_and_on_the_hub()
    {
        await using var h = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var recorder = Build.ToolCallRecorder(h.Paths, TimeProvider.System, NullLogger<ToolCallRecorder>.Instance, h.Hub);
        var worker = new ScriptedWorker([Start("c1", "a.cs"), End("c1"), Start("c2", "b.cs")]);
        var jobId = Guid.NewGuid().ToString("N");
        var id = await CreateTaskAsync(h, repo, jobId, "s1", worker.Name);
        using var sub = h.Hub.SubscribeJob(jobId);

        await Orchestrator(h, worker, recorder).RunAsync(id, CancellationToken.None, CancellationToken.None);

        var page = recorder.Read(jobId);
        Assert.True(page.Exists);
        Assert.Equal(2, page.Items.Count);
        var first = page.Items[0];
        Assert.Equal(ToolCallState.Ok, first.State);
        Assert.Equal("a.cs", first.Target);
        Assert.Equal(ToolCallSource.Worker, first.Source);
        Assert.Equal("s1", first.SubtaskId);
        Assert.Equal(id, first.TaskId);
        Assert.Equal(worker.Name, first.Worker);
        // The call that never reported its end is closed as unknown when the run ends.
        Assert.Equal(ToolCallState.Unknown, page.Items[1].State);

        var seen = new List<StreamEvent>();
        while (sub.Reader.TryRead(out var e))
            if (e.Type == EventTypes.ToolCall)
                seen.Add(e);
        Assert.True(seen.Count >= 4); // c1 start, c1 end, c2 start, c2 unknown
    }

    [Fact]
    public async Task Cancelling_a_task_leaves_no_call_running()
    {
        await using var h = await CoreHarness.CreateAsync();
        using var repo = await TempGitRepo.CreateAsync();
        var recorder = Build.ToolCallRecorder(h.Paths, TimeProvider.System, NullLogger<ToolCallRecorder>.Instance, h.Hub);
        var worker = new ScriptedWorker([Start("c1", "a.cs")], hang: true);
        var jobId = Guid.NewGuid().ToString("N");
        var id = await CreateTaskAsync(h, repo, jobId, "s1", worker.Name);
        using var cts = new CancellationTokenSource();

        var run = Orchestrator(h, worker, recorder).RunAsync(id, cts.Token, CancellationToken.None);
        await worker.Sent.Task.WaitAsync(TestTimeouts.Flow);
        await cts.CancelAsync();
        await run.WaitAsync(TestTimeouts.Flow);

        var call = Assert.Single(recorder.Read(jobId).Items);
        Assert.Equal(ToolCallState.Unknown, call.State);
        Assert.NotNull(call.EndedAt);
    }

    [Fact]
    public async Task The_lead_of_a_job_records_its_calls_as_the_lead_subtask()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var recorder = Build.ToolCallRecorder(h.Paths, TimeProvider.System, NullLogger<ToolCallRecorder>.Instance, h.Hub);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { PlanOnly = true });
        var options = Options.Create(h.Options);
        var runner = Build.JobRunner(
            new LinesLead(Start("l1", "README.md"), End("l1"), Start("l2", "src/B.cs")),
            h.Scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            h.Repair, h.Worktrees, h.Paths, recorder: recorder);

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var page = recorder.Read(jobId);
        Assert.Equal(2, page.Items.Count);
        Assert.All(page.Items, c =>
        {
            Assert.Equal(ToolCallSource.Lead, c.Source);
            Assert.Equal("lead", c.SubtaskId);
            Assert.Equal(jobId, c.TaskId);
        });
        Assert.Equal(ToolCallState.Ok, page.Items[0].State);
        Assert.Equal(ToolCallState.Unknown, page.Items[1].State);
    }
}
