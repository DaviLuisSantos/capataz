using Capataz.Core;
using Capataz.Core.Api;
using Capataz.Core.Artifacts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>What the merge of a finished job does to a folder without git.</summary>
[Trait("Category", "Slow")]
public sealed class FolderDeliveryTests : IDisposable
{
    private readonly CapatazFactory _factory = new();
    private readonly TempDir _folder = new("capataz-plain");
    private readonly TempDir _source = new("capataz-artifact");
    private readonly WebApplicationFactory<Program> _host;

    public FolderDeliveryTests()
    {
        File.WriteAllText(Path.Combine(_folder.Path, "notes.txt"), "hello\n");
        _host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.Configure<CapatazOptions>(o =>
            {
                o.Router.Enabled = false;
                o.PlainFolders.Enabled = true;
            });
            services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "dsh", FileName = "dsh.txt" }));
        }));
        _host.CreateClient();
    }

    public void Dispose()
    {
        _host.Dispose();
        _factory.Dispose();
        _folder.Dispose();
        _source.Dispose();
    }

    private IEventStore Store => _host.Services.GetRequiredService<IEventStore>();

    private async Task<string> RunJobAsync(string repoPath)
    {
        var service = _host.Services.GetRequiredService<JobService>();
        var accepted = await service.AcceptAsync(
            new CreateJobRequest(repoPath, "Add the thing", null, null, ["dsh"], null, null, SkipPlan: true, AdoptFolder: true));
        var deadline = DateTime.UtcNow + TestTimeouts.Flow;
        while (!(await service.GetAsync(accepted.Id))!.IsTerminal)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Job {accepted.Id} did not finish.");
            await Task.Delay(20);
        }
        return accepted.Id;
    }

    private Task<MergeResponse> MergeAsync(string jobId) =>
        _host.Services.GetRequiredService<JobMerger>().MergeAsync(jobId, CancellationToken.None);

    [Fact]
    public async Task The_final_video_lands_in_the_folder_on_merge()
    {
        var jobId = await RunJobAsync(_folder.Path);
        var video = Path.Combine(_source.Path, "final.mp4");
        await File.WriteAllTextAsync(video, "video");
        await _host.Services.GetRequiredService<ArtifactStore>()
            .StoreAsync(jobId, video, "out/final.mp4", ArtifactRoles.Final, null, null, null, CancellationToken.None);

        var merge = await MergeAsync(jobId);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Equal("video", await File.ReadAllTextAsync(Path.Combine(_folder.Path, "out", "final.mp4")));
        Assert.Single(await Store.ReadJobAsync(jobId), e => e.Type == JobEventTypes.ArtifactsExported);
    }

    [Fact]
    public async Task A_change_made_in_the_folder_during_the_job_is_committed_before_the_merge()
    {
        var jobId = await RunJobAsync(_folder.Path);
        await File.WriteAllTextAsync(Path.Combine(_folder.Path, "notes.txt"), "changed\n");

        var merge = await MergeAsync(jobId);

        Assert.True(merge.Status == MergeStatuses.Merged, merge.Message);
        Assert.Equal("changed\n", await File.ReadAllTextAsync(Path.Combine(_folder.Path, "notes.txt")));
        Assert.True(File.Exists(Path.Combine(_folder.Path, "dsh.txt")));
    }

    [Fact]
    public async Task A_git_repository_with_no_final_artifact_merges_as_before()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var jobId = await RunJobAsync(repo.Path);

        // Two devices ask for it at the same time.
        var merges = await Task.WhenAll(MergeAsync(jobId), MergeAsync(jobId));

        Assert.All(merges, merge => Assert.True(merge.Status == MergeStatuses.Merged, merge.Message));
        var events = await Store.ReadJobAsync(jobId);
        Assert.Single(events, e => e.Type == JobEventTypes.JobMerged);
        Assert.DoesNotContain(events, e => e.Type == JobEventTypes.ArtifactsExported);
    }
}
