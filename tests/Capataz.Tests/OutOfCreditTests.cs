using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// A worker whose provider account has no balance, with no other enabled worker to take over (the tests disable them), stops the job: no repair (which
/// would reach Claude for a subtask that never ran) and no planned retry.
/// </summary>
public class OutOfCreditTests
{
    private const string Error = "dsh: QUOTA: Insufficient Balance (request_id: 17f0)";

    private static readonly FakeWorkerOptions Broke = new()
    {
        Name = "fake-broke", MakeChanges = false, ExitCode = 1, FinalMessage = "", ErrorTail = Error,
    };

    private static Subtask S(string id, string worker) =>
        new(id, $"Title {id}", $"Do {id}", [$"{id}.txt"], [], "done", worker);

    /// <summary>Leaves the broke worker alone in the catalog: a provider refusal opens the pool to every enabled worker.</summary>
    private static void NoOtherWorker(CoreHarness h)
    {
        foreach (var worker in new[] { "fake", "fake-noop", "fake-slow" })
            h.Options.Workers[worker] = new Capataz.Core.WorkerEntryOptions { Enabled = false };
    }

    [Theory]
    [InlineData("Worker exited with code 1 without changing any file. Worker stderr: dsh: QUOTA: Insufficient Balance (request_id: 1)", true)]
    [InlineData("Error: insufficient_quota", true)]
    [InlineData("Your credit balance is too low to access the API", true)]
    [InlineData("You exceeded your current quota, please check your plan", true)]
    [InlineData("You exceeded your current quota. Quota exceeded for metric: input token count, input tokens per minute limit exceeded", false)]
    [InlineData("exceeded your current quota: RequestsPerMinute limit; insufficient balance", true)]
    [InlineData("gemini HTTP 402: Your prepayment credits are depleted.", true)]
    [InlineData("Your credits are depleted (limit: 10 requests per minute)", true)]
    [InlineData("dsh: AUTH_FAILED: bad key", false)]
    [InlineData("dsh: RATE_LIMITED: try again", false)]
    [InlineData(null, false)]
    public void Recognises_the_providers_balance_errors(string? reason, bool expected) =>
        Assert.Equal(expected, WorkerFailures.SaysOutOfCredit(reason));

    [Fact]
    public async Task Subtask_fails_without_repair_and_the_schedule_reports_the_kind()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Broke);
        NoOtherWorker(h);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake-broke"] });

        var result = await h.Scheduler.RunAsync(jobId, new Plan([S("A", "fake-broke")]), job, 60, CancellationToken.None)
            .WaitAsync(TestTimeouts.Flow);

        Assert.False(result.Succeeded);
        Assert.Equal(WorkerFailures.OutOfCredit, result.FailureKind);
        Assert.Contains("Insufficient Balance", result.FailureReason);
        Assert.Empty(h.Repair.Calls);
    }

    [Fact]
    public async Task Skip_plan_job_fails_with_the_kind_and_is_not_escalated()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(2, Broke);
        NoOtherWorker(h);
        var escalator = new RecordingEscalator();
        var runner = h.CreateJobRunner(new FakeLead(), escalator: escalator);
        var (jobId, job) = await h.CreateJobAsync(repo, configure: j => j with
        {
            AllowedWorkers = ["fake-broke"], SkipPlan = true, EscalateOnFailure = true,
            Decision = new RouteDecision(false, "fake-broke", null, null, false, "reason", "haiku", AutoWorkers: false),
        });

        await runner.RunAsync(jobId, job, CancellationToken.None, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        var state = JobProjection.Fold(await h.Store.ReadJobAsync(jobId), DateTimeOffset.UtcNow);
        Assert.Equal(JobStatus.Failed, state.Status);
        Assert.Equal(WorkerFailures.OutOfCredit, state.FailureKind);
        Assert.Equal(0, escalator.Calls);
        Assert.Empty(h.Repair.Calls);
    }

    private sealed class RecordingEscalator : IJobEscalator
    {
        public int Calls { get; private set; }

        public Task<string?> EscalateAsync(
            string jobId, JobCreated job, string reason, IReadOnlyList<string> lastOutput, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult<string?>(null);
        }
    }
}
