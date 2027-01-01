using System.Net;
using System.Net.Http.Json;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Core.Workspaces;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>A paused project starts nothing; taken back, its jobs leave in order and one at a time.</summary>
public sealed class ProjectPauseTests : IAsyncLifetime
{
    private readonly CapatazFactory _factory = new();
    private readonly CountingWorker _worker = new();
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _client = null!;
    private TempGitRepo _repo = null!;

    public async Task InitializeAsync()
    {
        _repo = await TempGitRepo.CreateAsync();
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddSingleton<IWorker>(_worker)));
        _client = _host.CreateClient();
    }

    public Task DisposeAsync()
    {
        _host.Dispose();
        _factory.Dispose();
        _repo.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>"fake-count": writes a file per run; <see cref="Hang"/> makes a run wait for its cancel.</summary>
    private sealed class CountingWorker : IWorker
    {
        private int _calls, _now;

        public int Calls => Volatile.Read(ref _calls);
        public int MostAtOnce { get; private set; }
        public bool Hang { get; set; }
        public string Name => "fake-count";

        public async Task<WorkerResult> RunAsync(
            string workingDirectory, string prompt, TimeSpan timeLimit, Func<OutputLine, ValueTask> onProgress,
            CancellationToken cancellationToken, WorkerSettings? settings = null)
        {
            var call = Interlocked.Increment(ref _calls);
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _now));
            try
            {
                if (Hang)
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                await File.WriteAllTextAsync(Path.Combine(workingDirectory, $"run{call}.txt"), "done\n", CancellationToken.None);
                return new WorkerResult(0, new TokenUsage(10, 0, 0, 5, 0), $"Wrote run{call}.txt.", false, false, TimeSpan.Zero, 0m);
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }
    }

    private T Get<T>() where T : notnull => _host.Services.GetRequiredService<T>();

    private JobService Service => Get<JobService>();

    private async Task<string> ProjectAsync(string name) =>
        (await Get<IWorkspaceStore>().CreateAsync(new WorkspaceUpsert(name, RepoPath: _repo.Path))).Workspace.Id;

    private async Task<string> AcceptAsync(string prompt, string? workspaceId) =>
        (await Service.AcceptAsync(new(_repo.Path, prompt, "exit 0", "exit 0", ["fake-count"], null, null, SkipPlan: true, WorkspaceId: workspaceId))).Id;

    private async Task PauseAsync(string workspaceId, object body) =>
        (await _client.PostAsJsonAsync($"/workspaces/{workspaceId}/pause", body)).EnsureSuccessStatusCode();

    private async Task<JobState> DoneAsync(string id)
    {
        var job = await _client.WaitForJobAsync(id, j => j.IsTerminal);
        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        return job;
    }

    private async Task<TaskEvent> EventAsync(string id, string type) =>
        Assert.Single(await Get<IEventStore>().ReadJobAsync(id), e => e.Type == type);

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_paused_project_calls_no_model_and_its_jobs_leave_in_order_one_at_a_time()
    {
        var project = await ProjectAsync("paused");
        await PauseAsync(project, new { reason = "on holiday" });

        var first = await AcceptAsync("first", project);
        var second = await AcceptAsync("second", project);
        foreach (var id in new[] { first, second })
            Assert.Equal(ProjectGate.Paused, (await _client.WaitForJobAsync(id, j => j.DeferredReason is not null)).DeferredReason);
        // The other projects go on, and do not see the jobs held as work in progress.
        await DoneAsync(await AcceptAsync("elsewhere", await ProjectAsync("other")));
        Assert.Equal(1, _worker.Calls);
        Assert.DoesNotContain(await Get<IEventStore>().ReadJobAsync(first), e => e.Type == JobEventTypes.JobCreated);
        Assert.Equal(HttpStatusCode.Conflict, (await _client.PostAsJsonAsync($"/workspaces/{project}/instructions/refresh", new { })).StatusCode);

        var back = await (await _client.PostAsync($"/workspaces/{project}/resume", null)).Content.ReadFromJsonAsync<WorkspaceDetail>(CapatazJson.Options);
        Assert.Null(back!.Workspace.Pause);
        await DoneAsync(first);
        await DoneAsync(second);

        Assert.Equal(1, _worker.MostAtOnce);
        // Only when the first one ended.
        Assert.True((await EventAsync(second, JobEventTypes.JobReady)).Id > (await EventAsync(first, JobEventTypes.JobCompleted)).Id);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task What_was_running_is_paused_with_the_project_and_goes_on_first()
    {
        _worker.Hang = true;
        var project = await ProjectAsync("p");
        var running = await AcceptAsync("running", project);
        await _client.WaitForJobAsync(running, _ => _worker.Calls == 1);
        await PauseAsync(project, new { running = "pause" });
        Assert.True((await _client.WaitForJobAsync(running, j => j.IsTerminal)).Paused);
        var asked = await AcceptAsync("asked meanwhile", project);
        await _client.WaitForJobAsync(asked, j => j.DeferredReason is not null);

        var refused = await Service.ResumeAsync(running);
        Assert.Equal((JobResumeStatus.NotResumable, ProjectGate.Refusal), (refused.Status, refused.Detail));

        _worker.Hang = false;
        (await _client.PostAsync($"/workspaces/{project}/resume", null)).EnsureSuccessStatusCode();
        await DoneAsync(asked);

        Assert.Equal(JobStatus.Completed, (await Service.GetAsync(running))!.Status);
        Assert.True((await EventAsync(asked, JobEventTypes.JobReady)).Id > (await EventAsync(running, JobEventTypes.JobCompleted)).Id);
    }

    [Fact]
    public async Task A_job_held_at_the_last_shutdown_is_held_again_until_the_pause_ends_by_itself()
    {
        var project = await ProjectAsync("p");
        await Get<ProjectPauses>().PauseAsync(project, null, DateTimeOffset.UtcNow.AddHours(1), pauseRunning: false);
        // As an earlier run of the server left it: nothing here runs it.
        var id = Guid.CreateVersion7().ToString("N");
        var scope = new EventScope(id, null);
        await Get<IEventStore>().AppendAsync(id, JobEventTypes.JobAccepted, new JobAccepted(
            new(_repo.Path, "held", "exit 0", "exit 0", ["fake-count"], null, null, SkipPlan: true, WorkspaceId: project)), scope);
        await Get<IEventStore>().AppendAsync(id, JobEventTypes.JobDeferred, new JobDeferred(ProjectGate.Paused), scope);

        Assert.True(await Service.ReadmitAsync(id));
        await _client.WaitForJobAsync(id, _ => Get<JobAdmission>().Waiting == 1);
        Assert.Equal(0, _worker.Calls);

        await Get<ProjectPauses>().PauseAsync(project, null, DateTimeOffset.UtcNow.AddMilliseconds(50), pauseRunning: false);
        await _client.WaitForJobAsync(id, j => !j.Deferred);

        // Held once, not twice, and let go by the end of the pause.
        await EventAsync(id, JobEventTypes.JobDeferred);
        Assert.Equal(ProjectGate.Resumed, (await EventAsync(id, JobEventTypes.JobReady)).GetPayload<JobReady>().Reason);
        // The job looks at the time and may leave first; the loop takes the pause off the project right after.
        using var limit = new CancellationTokenSource(TestTimeouts.Flow);
        while ((await Get<IWorkspaceStore>().GetAsync(project))!.Workspace.Pause is not null)
            await Task.Delay(10, limit.Token);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_project_taken_back_before_its_job_stopped_goes_on_with_it()
    {
        _worker.Hang = true;
        var project = await ProjectAsync("p");
        var id = await AcceptAsync("running", project);
        await _client.WaitForJobAsync(id, _ => _worker.Calls == 1);

        _worker.Hang = false;
        await PauseAsync(project, new { running = "pause" });
        (await _client.PostAsync($"/workspaces/{project}/resume", null)).EnsureSuccessStatusCode();

        await _client.WaitForJobAsync(id, j => j.Status == JobStatus.Completed);
    }

    [Fact]
    public async Task A_job_held_by_a_second_pause_does_not_wait_for_itself()
    {
        var project = await ProjectAsync("p");
        var (gate, pauses) = (Get<ProjectGate>(), Get<ProjectPauses>());
        var id = Guid.CreateVersion7().ToString("N");
        TaskCompletionSource held = new(), left = new(), heldAgain = new(), leftAgain = new(), pausedAgain = new();
        async Task PassAsync(TaskCompletionSource waiting, TaskCompletionSource passed, CancellationToken ct)
        {
            using (await gate.WaitAsync(id, project, DateTimeOffset.UnixEpoch, false, () => { waiting.SetResult(); return Task.CompletedTask; }, ct))
                passed.SetResult();
        }

        await pauses.PauseAsync(project, null, null, pauseRunning: false);
        Get<JobRunnerHost>().StartPreparing(id, async (ct, _) =>
        {
            await PassAsync(held, left, ct);
            await pausedAgain.Task;
            await PassAsync(heldAgain, leftAgain, ct);
            return null;
        });
        var limit = TimeSpan.FromSeconds(20);
        await held.Task.WaitAsync(limit);
        await pauses.ResumeAsync(project);
        await left.Task.WaitAsync(limit);
        await pauses.PauseAsync(project, null, null, pauseRunning: false);
        pausedAgain.SetResult();
        await heldAgain.Task.WaitAsync(limit);
        await pauses.ResumeAsync(project);
        await leftAgain.Task.WaitAsync(limit);
    }

    [Theory]
    [InlineData("{\"until\":\"2020-01-01T00:00:00Z\"}", "until")]
    [InlineData("{\"running\":\"stop\"}", "running")]
    public async Task A_pause_that_makes_no_sense_is_refused(string body, string field)
    {
        var response = await _client.PostAsync($"/workspaces/{await ProjectAsync("p")}/pause",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"\"{field}\"", await response.Content.ReadAsStringAsync());
    }
}
