using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>A job asked for a folder without git: what is rejected, and where an accepted one starts from.</summary>
[Trait("Category", "Slow")]
public sealed class FolderAdoptionRequestTests : IDisposable
{
    private readonly CapatazFactory _factory = new();
    private readonly TempDir _folder = new("capataz-plain");
    private WebApplicationFactory<Program>? _host;

    public FolderAdoptionRequestTests() => File.WriteAllText(Path.Combine(_folder.Path, "notes.txt"), "hello\n");

    public void Dispose()
    {
        _host?.Dispose();
        _factory.Dispose();
        _folder.Dispose();
    }

    private JobService Start(bool enabled)
    {
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = false;
                o.PlainFolders.Enabled = enabled;
            });
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "dsh", FileName = "dsh.txt" }));
        }));
        _host.CreateClient();
        return _host.Services.GetRequiredService<JobService>();
    }

    private static CreateJobRequest Request(string repoPath, bool? adopt = null) =>
        new(repoPath, "Add the thing", null, null, ["dsh"], null, null, SkipPlan: true, AdoptFolder: adopt);

    private async Task<TaskEvent[]> FinishedEventsAsync(JobService service, string jobId)
    {
        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        while (!(await service.GetAsync(jobId))!.IsTerminal)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Job {jobId} did not finish.");
            await Task.Delay(20);
        }
        return [.. (await _host!.Services.GetRequiredService<IEventStore>().ReadJobAsync(jobId)).Where(e => e.TaskId == jobId)];
    }

    [Fact]
    public async Task Without_the_flag_the_request_is_rejected_and_says_how()
    {
        var service = Start(enabled: true);

        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.AcceptAsync(Request(_folder.Path)));

        var message = Assert.Single(ex.Errors["repoPath"]);
        Assert.Contains("adoptFolder", message);
        Assert.Contains("PlainFolders:Enabled", message);
        Assert.False(File.Exists(Path.Combine(_folder.Path, ".git")));
    }

    [Fact]
    public async Task With_the_option_off_the_flag_is_not_enough()
    {
        var service = Start(enabled: false);

        var ex = await Assert.ThrowsAsync<JobValidationException>(() => service.AcceptAsync(Request(_folder.Path, adopt: true)));

        Assert.True(ex.Errors.ContainsKey("repoPath"));
        Assert.False(File.Exists(Path.Combine(_folder.Path, ".git")));
    }

    [Fact]
    public async Task An_adopted_folder_starts_the_job_from_the_commit_of_its_state()
    {
        var service = Start(enabled: true);

        var accepted = await service.AcceptAsync(Request(_folder.Path, adopt: true));
        var events = await FinishedEventsAsync(service, accepted.Id);

        var types = events.Select(e => e.Type).ToList();
        var adoptedAt = types.IndexOf(JobEventTypes.FolderAdopted);
        var createdAt = types.IndexOf(JobEventTypes.JobCreated);
        Assert.True(adoptedAt >= 0 && adoptedAt < createdAt, string.Join(", ", types));
        var adopted = events[adoptedAt].GetPayload<FolderAdopted>();
        Assert.True(adopted.Initialized);
        Assert.Equal(adopted.Commit, events[createdAt].GetPayload<JobCreated>().BaseCommit);
    }

    [Fact]
    public async Task A_git_repository_is_accepted_as_before_and_writes_no_folder_event()
    {
        var service = Start(enabled: true);
        using var repo = await TempGitRepo.CreateAsync();

        var accepted = await service.AcceptAsync(Request(repo.Path, adopt: true));
        var events = await FinishedEventsAsync(service, accepted.Id);

        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.FolderAdopted);
        var created = events.Single(e => e.Type == JobEventTypes.JobCreated).GetPayload<JobCreated>();
        Assert.Equal(repo.InitialCommit, created.BaseCommit);
    }
}
