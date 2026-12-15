using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Budget;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.Extensions.Logging.Abstractions;

namespace Capataz.Tests;

/// <summary>The route of every model call is saved with the job and projected into <see cref="JobState.Routes"/>.</summary>
public class RouteTelemetryTests
{
    [Fact]
    public async Task A_job_with_a_lead_two_subtasks_and_a_repair_has_four_routes()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(
            extraWorkers: [new FakeWorkerOptions { Name = "fake-silent", MakeChanges = false, FinalMessage = "" }]);
        h.Options.Repair.Rung1Worker = "fixer";
        var options = Microsoft.Extensions.Options.Options.Create(h.Options);
        var repair = new RepairEngine(
            new WorkerRegistry([new FakeWorker(new FakeWorkerOptions { Name = "fixer", FileName = "fixed.txt" })]),
            new FakeWorker(new FakeWorkerOptions { Name = "claude" }),
            h.Worktrees, new Verifier(h.Worktrees), h.Store, h.Paths, options, budget: h.Guard, policy: h.Policy);
        var scheduler = new JobScheduler(
            new QueuedSubtaskRunner(h.Store, h.Queue, h.Tasks, h.Hub), h.Store, repair, h.Guard, h.Policy);
        var lead = new FakeLead().Enqueue(new Plan([
            new Subtask("a", "A", "Write a file", ["FAKE_WORKER.txt"], [], "ok", "fake"),
            new Subtask("b", "B", "Write another file", ["fixed.txt"], ["a"], "ok", "fake-silent"),
        ]));
        var runner = new JobRunner(
            lead, scheduler, h.Store, options, NullLogger<JobRunner>.Instance,
            new JobIntegrator(h.Worktrees, h.Paths, h.Store),
            new JobVerifier(new Verifier(h.Worktrees), h.Worktrees, h.Store, options, h.Paths),
            repair, h.Worktrees, h.Paths, h.Guard, policy: h.Policy);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake", "fake-silent", "fixer"] });

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None);

        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Completed, state.Status);
        Assert.Equal(["lead", "subtask:a", "subtask:b", "repair:subtask:b"], state.Routes.Select(r => r.Target));
        Assert.Equal(["fake-lead", "fake", "fake-silent", "fixer"], state.Routes.Select(r => r.Route.Worker));
        Assert.Equal(["lead", "subtask", "subtask", "repair"], state.Routes.Select(r => r.Route.Role));
    }

    [Fact]
    public async Task A_budget_swap_is_saved_with_its_reason()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var policy = new ModelPolicy(h.Store, Microsoft.Extensions.Options.Options.Create(h.Options), new SwapToFake());
        var scheduler = new JobScheduler(
            new QueuedSubtaskRunner(h.Store, h.Queue, h.Tasks, h.Hub), h.Store, h.Repair, policy: policy);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["dsh", "fake"] });
        var plan = new Plan([new Subtask("a", "A", "Write a file", ["FAKE_WORKER.txt"], [], "ok", "dsh")]);

        await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None);

        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        var saved = Assert.Single(state.Routes);
        Assert.Equal("subtask:a", saved.Target);
        Assert.Equal(("dsh", "fake", RouteReasons.BudgetSwap),
            (saved.Route.PlannedWorker, saved.Route.Worker, saved.Route.Reason));
        Assert.True(saved.Route.Diverged);
    }

    [Fact]
    public void An_old_log_without_routes_projects_without_entries()
    {
        var at = new DateTimeOffset(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
        var id = 0;
        TaskEvent E(string type, string json, string? subtaskId = null) =>
            new(++id, "job1", id, type, at, JsonDocument.Parse(json).RootElement.Clone(), "job1", subtaskId);
        var created = JsonSerializer.Serialize(
            new JobCreated("repo", "do it", null, null, ["dsh"], "HEAD", "abc", false), CapatazJson.Options);

        var state = JobProjection.Fold([
            E(JobEventTypes.JobCreated, created),
            E(JobEventTypes.PlanRequested, """{"attempt":1,"lead":"claude","lean":false,"previousError":null}"""),
            E(JobEventTypes.SubtaskScheduled,
                """{"subtaskId":"a","taskId":"ta","worker":"dsh","branch":"br","mergeBranches":[]}"""),
            E(JobEventTypes.RepairStarted,
                """{"target":"subtask:a","rung":1,"attempt":1,"worker":"dsh","trigger":"build_failed"}""", "a"),
        ], at);

        Assert.Empty(state.Routes);
    }

    /// <summary>Swaps every worker for <c>fake</c>.</summary>
    private sealed class SwapToFake : IBudgetGuard
    {
        public Task<BudgetDecision> CheckWorkerAsync(string worker, IReadOnlyList<string> allowedWorkers, string? jobId,
            string? subtaskId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Swap, "fake", "money limit"));

        public Task<BudgetDecision> CheckClaudeCallAsync(string? jobId, bool force, CancellationToken ct) =>
            Task.FromResult(new BudgetDecision(BudgetAction.Allow, "claude", null));

        public Task<BudgetStatus> GetStatusAsync(DateTimeOffset? now, CancellationToken ct) => Task.FromResult(
            new BudgetStatus("2026-11", 0, null, 0, 0, 100, 0, null, false, false));
    }
}
