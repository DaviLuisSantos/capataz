using System.Text.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

public sealed class PairedReportTests : IAsyncLifetime
{
    private readonly CapatazFactory _factory = new();
    private WebApplicationFactory<Program>? _host;
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync() => _repo = await TempGitRepo.CreateAsync();

    public Task DisposeAsync()
    {
        _host?.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        return Task.CompletedTask;
    }

    private static PairedCell Cell(string task, string arm, bool? success, double cost = 0, double seconds = 0) =>
        new(task, arm, $"{task}-{arm}", success, cost, seconds);

    [Fact]
    public void The_arms_are_compared_over_the_same_tasks()
    {
        // a solves t1 and t2, b solves t2 and t3: together they solve three of four.
        var report = PairedReportService.Build("s",
        [
            Cell("t1", "a", true, 0.10, 10), Cell("t1", "b", false, 0.30, 50),
            Cell("t2", "a", true, 0.10, 20), Cell("t2", "b", true, 0.30, 40),
            Cell("t3", "a", false, 0.10, 30), Cell("t3", "b", true, 0.30, 30),
            Cell("t4", "a", false, 0.10, 40), Cell("t4", "b", false, 0.30, 20),
            Cell("t5", "a", true), Cell("t5", "b", null),
        ]);

        Assert.Equal((5, 1, 4), (report.Tasks, report.Pending, report.CompleteTasks));
        var a = report.Arms[0];
        Assert.Equal(("a", 5, 3), (a.Arm, a.N, a.Successes));
        var b = report.Arms[1];
        Assert.Equal(("b", 4, 2), (b.Arm, b.N, b.Successes));
        Assert.Equal(35, b.MedianSeconds, 6);

        var diff = Assert.Single(report.Differences);
        Assert.Equal(("a", "b", 4), (diff.A, diff.B, diff.Tasks));
        Assert.Equal(0, diff.RateDiff, 6);
        Assert.Equal(-0.20, diff.CostDiffUsd, 6);
        Assert.True(diff.CostHigh < 0, "a is cheaper on every task");
        Assert.Equal(-10, diff.SecondsDiff, 6);
        Assert.True(diff.RateLow < 0 && diff.RateHigh > 0);

        Assert.Equal(0.5, report.BestRate, 6);
        Assert.Equal(0.75, report.OracleRate, 6);
        Assert.Equal(0.25, report.Gap, 6);
        Assert.True(report.GapLow >= 0 && report.GapHigh <= 1);
    }

    [Fact]
    public void An_arm_that_solves_all_the_others_solve_leaves_no_gap()
    {
        var report = PairedReportService.Build("s",
        [
            Cell("t1", "a", true), Cell("t1", "b", true),
            Cell("t2", "a", true), Cell("t2", "b", false),
            Cell("t3", "a", false), Cell("t3", "b", false),
        ]);

        Assert.Equal("a", report.BestArm);
        Assert.Equal(0, report.Gap, 6);
        Assert.Equal((0d, 0d), (report.GapLow, report.GapHigh));
    }

    [Fact]
    public void A_run_that_ended_for_no_fault_of_the_task_counts_in_no_rate()
    {
        var report = PairedReportService.Build("s",
        [
            Cell("t1", "a", true), Cell("t1", "b", false) with { Void = "worker_out_of_credit" },
            Cell("t2", "a", true), Cell("t2", "b", true),
        ]);

        Assert.Equal(1, report.Voided);
        Assert.Equal(1, report.CompleteTasks);
        Assert.Equal(("b", 1, 1), (report.Arms[1].Arm, report.Arms[1].N, report.Arms[1].Successes));
        Assert.DoesNotContain(report.Cells, c => c.Task == "t1" && c.Arm == "b");
    }

    [Fact]
    public void A_set_with_nothing_ended_has_no_comparison()
    {
        var report = PairedReportService.Build("s", [Cell("t1", "a", null), Cell("t1", "b", null)]);

        Assert.Equal((1, 2, 0), (report.Tasks, report.Pending, report.CompleteTasks));
        Assert.Null(report.BestArm);
        Assert.Empty(report.Differences);
    }

    [Fact]
    public void A_paired_set_reads_the_swarm_of_an_arm_and_leaves_it_null_when_absent()
    {
        const string json = """
            {
              "name": "s",
              "arms": [
                { "name": "a", "worker": "codex", "swarm": "on" },
                { "name": "b", "worker": "dsh" }
              ],
              "tasks": []
            }
            """;

        var set = JsonSerializer.Deserialize<PairedSet>(json, CapatazJson.Options)!;

        Assert.Equal("on", set.Arms[0].Swarm);
        Assert.Null(set.Arms[1].Swarm);
    }

    private sealed class NoRouter : IRouter
    {
        public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct) =>
            throw new InvalidOperationException("a paired run fixes its worker and its plan");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_paired_run_is_a_job_on_the_named_worker_and_shows_in_its_set()
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddSingleton<IRouter>(new NoRouter());
            foreach (var name in new[] { "dsh", "codex" })
                services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = name, FileName = $"{name}.txt" }));
        }));
        _host.CreateClient();
        var service = _host.Services.GetRequiredService<JobService>();
        var paired = _host.Services.GetRequiredService<IPairedReportService>();

        var ids = new List<string>();
        foreach (var worker in new[] { "dsh", "codex" })
            ids.Add((await service.AcceptAsync(new CreateJobRequest(_repo.Path, "Add the thing", null, null, [worker], null, null,
                SkipPlan: true, EscalateOnFailure: false, Question: false, Paired: new PairedRun("Set-1", "t1", worker)))).Id);

        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        foreach (var id in ids)
        {
            while (!(await service.GetAsync(id))!.IsTerminal)
            {
                Assert.True(DateTime.UtcNow < deadline, "the paired jobs did not end");
                await Task.Delay(20);
            }
        }

        var first = (await service.GetAsync(ids[0]))!;
        Assert.True(first.Status == JobStatus.Completed, first.Reason);
        Assert.Equal(["dsh"], first.AllowedWorkers);
        Assert.Null(first.EscalatedTo);

        var report = await paired.GetAsync("set-1", CancellationToken.None);
        Assert.Equal((1, 0, 1), (report.Tasks, report.Pending, report.CompleteTasks));
        Assert.Equal(["codex", "dsh"], report.Arms.Select(a => a.Arm));
        Assert.All(report.Arms, a => Assert.Equal(1, a.Successes));
        Assert.Empty((await paired.GetAsync("other", CancellationToken.None)).Cells);
    }

    [Fact]
    public void Named_workers_without_any_subscription_window_have_nothing_to_wait_for()
    {
        IReadOnlyList<QuotaSignal> quotas = [new("codex", 90, "week", null)];

        Assert.Equal(new AdmissionDecision(true, JobAdmission.NoQuota),
            JobAdmission.Decide(quotas, ["dsh"], false, TimeSpan.Zero, new AdmissionOptions(), noSubscription: true));
        Assert.False(JobAdmission.Decide(quotas, ["dsh"], true, TimeSpan.Zero, new AdmissionOptions(), noSubscription: true).Admit);
        Assert.False(JobAdmission.Decide(quotas, ["codex"], false, TimeSpan.Zero, new AdmissionOptions()).Admit);
        Assert.False(JobAdmission.Decide(quotas, [], false, TimeSpan.Zero, new AdmissionOptions()).Admit);
        // A subscription with no reading yet (right after a start) is not a worker without quota.
        Assert.False(JobAdmission.Decide([], ["codex"], false, TimeSpan.Zero, new AdmissionOptions()).Admit);
    }
}
