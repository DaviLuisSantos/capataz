using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Persistence;
using Capataz.Core.Contracts;
using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Kinds;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class SubtaskCheckCommandTests
{
    [Fact]
    public async Task A_non_code_job_is_checked_by_its_subtask_stages()
    {
        var command = await CommandAsync(JobKinds.Motion,
            new CheckStage("lint", "run lint", "subtask"),
            new CheckStage("types", "run types", "subtask"),
            new CheckStage("render", "run render", "final"));

        Assert.Equal("run lint && run types", command);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(JobKinds.Motion)]
    public async Task A_code_job_or_one_without_stages_keeps_the_compile_check(string? kind)
    {
        CheckStage[] stages = kind is null ? [new CheckStage("lint", "run lint", "subtask")] : [];

        Assert.Equal("dotnet build App.sln", await CommandAsync(kind, stages));
    }

    private static async Task<string?> CommandAsync(string? kind, params CheckStage[] stages)
    {
        using var repo = new TempDir("capataz-check");
        await using var h = await CoreHarness.CreateAsync();
        var jobId = Guid.CreateVersion7().ToString("N");
        var job = new JobCreated(repo.Path, "Make it", null, "dotnet build App.sln", ["fake"], "HEAD", "abc", false, Kind: kind);
        await h.Store.AppendAsync(jobId, JobEventTypes.JobCreated, job, new EventScope(jobId, null));

        var options = Options.Create(new CapatazOptions());
        var pipeline = new CheckPipeline(new KindRegistry(), new FakeSource(stages), new UnusedStageRunner(),
            Build.ArtifactCollector(h.Paths, h.Store, options), h.Store,
            Build.FactualAudit(h.Store, h.Paths, new UnusedStageRunner()),
            Build.BrowserCheckStep(h.Store, h.Paths, new UnusedStageRunner(), options), options);
        var runner = new QueuedSubtaskRunner(h.Store, h.Queue, h.Tasks, h.Hub, pipeline);

        return await runner.CheckCommandAsync(new SubtaskRunRequest(
            jobId, new Subtask("s1", "First", "Do it", [], [], "done", "fake"), repo.Path, "Make it", "HEAD", "abc",
            "capataz/s1", [], null, 60));
    }

    private sealed class FakeSource(IReadOnlyList<CheckStage> stages) : IStageSource
    {
        public Task<IReadOnlyList<CheckStage>> StagesAsync(KindDefinition kind, RepoConfig? repo,
            Func<string, CancellationToken, Task<string?>> readFile, CancellationToken ct,
            Func<CancellationToken, Task<IReadOnlyList<string>>>? listFiles = null) => Task.FromResult(stages);
    }

    /// <summary>Listing the stages runs none of them.</summary>
    private sealed class UnusedStageRunner : IStageRunner
    {
        public Task<StageRun> RunAsync(string repo, string commit, CheckStage stage, TimeSpan timeout,
            Func<string, CancellationToken, Task>? afterRun, CancellationToken ct) => throw new NotSupportedException();

        public Task<string?> ReadFileAsync(string repo, string commit, string path, CancellationToken ct) =>
            Task.FromResult<string?>(null);
    }
}
