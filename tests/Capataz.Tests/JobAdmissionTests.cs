using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Orchestration;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>A deferrable job waits until no other job is running and a subscription has quota going unused.</summary>
public sealed class JobAdmissionTests : IAsyncLifetime
{
    private readonly CapatazFactory _factory = new();
    private readonly SwitchSignals _signals = new();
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

    private sealed class SwitchSignals : IRouteSignals
    {
        public volatile bool Idle;

        public Task<RouteSignals> GetAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult(new RouteSignals([Quota("codex", Idle)], []));
    }

    private sealed class DirectRouter : IRouter
    {
        public Task<RouteDecision> DecideAsync(RouteRequest request, CancellationToken ct) =>
            Task.FromResult(new RouteDecision(false, "dsh", null, null, false, "reason", "haiku"));
    }

    private static QuotaSignal Quota(string worker, bool underPace) => new(worker, 20, "week", null, null, underPace);

    private static readonly AdmissionOptions Options = new();

    [Fact]
    public void Another_job_running_always_holds_the_deferred_one()
    {
        var decision = JobAdmission.Decide([Quota("codex", true)], [], busy: true, TimeSpan.FromDays(3), Options);

        Assert.Equal(new AdmissionDecision(false, JobAdmission.Busy), decision);
    }

    [Fact]
    public void Idle_quota_of_a_worker_the_job_may_use_lets_it_in()
    {
        IReadOnlyList<QuotaSignal> quotas = [Quota("claude", false), Quota("codex", true)];

        Assert.Equal(new AdmissionDecision(true, "idle_quota: codex"), JobAdmission.Decide(quotas, [], false, TimeSpan.Zero, Options));
        Assert.Equal(new AdmissionDecision(true, "idle_quota: codex"), JobAdmission.Decide(quotas, ["Codex"], false, TimeSpan.Zero, Options));
        // The idle subscription is not one the request allows.
        Assert.Equal(new AdmissionDecision(false, JobAdmission.NoIdleQuota), JobAdmission.Decide(quotas, ["claude"], false, TimeSpan.Zero, Options));
    }

    [Fact]
    public void The_longest_wait_lets_the_job_in_unless_it_is_switched_off()
    {
        IReadOnlyList<QuotaSignal> quotas = [Quota("codex", false)];

        Assert.False(JobAdmission.Decide(quotas, [], false, TimeSpan.FromHours(23), Options).Admit);
        Assert.Equal(new AdmissionDecision(true, JobAdmission.MaxWait), JobAdmission.Decide(quotas, [], false, TimeSpan.FromHours(24), Options));
        Assert.False(JobAdmission.Decide(quotas, [], false, TimeSpan.FromDays(30), new AdmissionOptions { MaxWaitHours = 0 }).Admit);
    }

    [Fact]
    public void The_longest_wait_never_spends_a_named_subscription_near_its_limit()
    {
        IReadOnlyList<QuotaSignal> quotas = [new("codex", 70, "week", null), new("claude", 20, "week", null)];
        var late = TimeSpan.FromHours(30);

        Assert.Equal(new AdmissionDecision(false, JobAdmission.NearLimit), JobAdmission.Decide(quotas, ["codex"], false, late, Options, 60));
        // Another named worker still has room, or any worker may be used: the router keeps away from the full one.
        Assert.Equal(new AdmissionDecision(true, JobAdmission.MaxWait), JobAdmission.Decide(quotas, ["codex", "claude"], false, late, Options, 60));
        Assert.Equal(new AdmissionDecision(true, JobAdmission.MaxWait), JobAdmission.Decide(quotas, [], false, late, Options, 60));
        // Its pace gives it room again.
        IReadOnlyList<QuotaSignal> paced = [new("codex", 70, "week", null, Paced: 55)];
        Assert.Equal(new AdmissionDecision(true, JobAdmission.MaxWait), JobAdmission.Decide(paced, ["codex"], false, late, Options, 60));
    }

    private JobService Start()
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = true;
                o.Router.Executable = "capataz-no-such-claude";
                o.Admission.PollSeconds = 1;
            });
            services.AddSingleton<IRouter>(new DirectRouter());
            services.AddSingleton<IRouteSignals>(_signals);
            foreach (var name in new[] { "dsh", "codex" })
                services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = name, FileName = $"{name}.txt" }));
        }));
        _host.CreateClient();
        return _host.Services.GetRequiredService<JobService>();
    }

    private async Task<string[]> TypesAsync(string jobId) =>
        [.. (await _host!.Services.GetRequiredService<IEventStore>().ReadJobAsync(jobId))
            .Where(e => e.TaskId == jobId).Select(e => e.Type)];

    private async Task<JobState> WaitAsync(JobService service, string jobId, Func<JobState, bool> until)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        while (true)
        {
            var job = (await service.GetAsync(jobId))!;
            if (until(job))
                return job;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"Job {jobId} stuck in {job.Status} (deferred: {job.Deferred}).");
            await Task.Delay(100);
        }
    }

    private CreateJobRequest Request(bool deferrable = true) =>
        new(_repo.Path, "Add the thing", null, null, null, null, null, Deferrable: deferrable ? true : null);

    [Fact]
    public async Task A_deferrable_job_waits_for_idle_quota_and_then_runs()
    {
        var service = Start();

        var accepted = await service.AcceptAsync(Request());
        var waiting = await WaitAsync(service, accepted.Id, j => j.Deferred);

        Assert.Equal(JobStatus.Preparing, waiting.Status);
        Assert.Equal([JobEventTypes.JobAccepted, JobEventTypes.JobDeferred], await TypesAsync(accepted.Id));

        _signals.Idle = true;
        var job = await WaitAsync(service, accepted.Id, j => j.IsTerminal);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.False(job.Deferred);
        var types = await TypesAsync(accepted.Id);
        Assert.Equal([JobEventTypes.JobAccepted, JobEventTypes.JobDeferred, JobEventTypes.JobAdmitted, JobEventTypes.JobCreated],
            types[..4]);
    }

    [Fact]
    public async Task With_idle_quota_and_nothing_running_it_is_let_in_at_once()
    {
        _signals.Idle = true;
        var service = Start();

        var accepted = await service.AcceptAsync(Request());
        var job = await WaitAsync(service, accepted.Id, j => j.IsTerminal);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.DoesNotContain(JobEventTypes.JobDeferred, await TypesAsync(accepted.Id));
        Assert.Contains(JobEventTypes.JobAdmitted, await TypesAsync(accepted.Id));
    }

    [Fact]
    public async Task A_waiting_job_can_be_cancelled()
    {
        var service = Start();
        var accepted = await service.AcceptAsync(Request());
        await WaitAsync(service, accepted.Id, j => j.Deferred);

        Assert.Equal(CancelOutcome.CancellationRequested, await service.CancelAsync(accepted.Id));
        var job = await WaitAsync(service, accepted.Id, j => j.IsTerminal);

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.False(job.Deferred);
    }

    [Fact]
    public async Task A_deferrable_job_waits_while_its_named_worker_is_out()
    {
        _signals.Idle = true;
        var service = Start();
        var health = _host!.Services.GetRequiredService<IWorkerHealth>();
        health.RecordFailure("dsh", "QUOTA (402): Insufficient Balance");

        var accepted = await service.AcceptAsync(Request() with { AllowedWorkers = ["dsh"], SkipPlan = true });
        var waiting = await WaitAsync(service, accepted.Id, j => j.Deferred);
        var events = await _host.Services.GetRequiredService<IEventStore>().ReadJobAsync(accepted.Id);
        Assert.Equal(JobAdmission.WorkerUnavailable,
            events.Single(e => e.Type == JobEventTypes.JobDeferred).GetPayload<JobDeferred>().Reason);

        // Idle quota and nothing else running, and it still waits: it has not been let in.
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.JobAdmitted);
        Assert.True(waiting.Deferred);
        await service.CancelAsync(accepted.Id);
        Assert.Equal(JobStatus.Cancelled, (await WaitAsync(service, accepted.Id, j => j.IsTerminal)).Status);
    }

    [Fact]
    public async Task A_job_that_is_not_deferrable_never_waits()
    {
        var service = Start();

        var accepted = await service.AcceptAsync(Request(deferrable: false));
        var job = await WaitAsync(service, accepted.Id, j => j.IsTerminal);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.DoesNotContain(JobEventTypes.JobDeferred, await TypesAsync(accepted.Id));
    }

    [Fact]
    public async Task A_job_left_waiting_by_a_shutdown_waits_again()
    {
        var service = Start();
        var store = _host!.Services.GetRequiredService<IEventStore>();
        // As the last run left it: accepted and deferred, nothing running it.
        var jobId = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(jobId, null);
        await store.AppendAsync(jobId, JobEventTypes.JobAccepted, new JobAccepted(Request()), scope);
        await store.AppendAsync(jobId, JobEventTypes.JobDeferred, new JobDeferred(JobAdmission.NoIdleQuota), scope);

        Assert.True(await service.ReadmitAsync(jobId));
        Assert.False(await service.ReadmitAsync(jobId)); // already waiting here
        _signals.Idle = true;
        var job = await WaitAsync(service, jobId, j => j.IsTerminal);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        Assert.Single(await TypesAsync(jobId), t => t == JobEventTypes.JobDeferred);
    }
}
