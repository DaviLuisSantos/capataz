using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class ContractsTests
{
    private static readonly string SlowPass = OperatingSystem.IsWindows() ? "ping -n 3 127.0.0.1 >nul" : "sleep 2";

    [Fact]
    public void An_old_job_created_without_the_new_fields_deserializes_with_defaults()
    {
        const string json = """
            {"repoPath":"r","prompt":"p","testCommand":null,"buildCommand":null,"allowedWorkers":["dsh"],
             "baseRef":"main","baseCommit":"abc","planOnly":false}
            """;

        var job = System.Text.Json.JsonSerializer.Deserialize<JobCreated>(json, CapatazJson.Options);

        Assert.NotNull(job);
        Assert.Null(job.Race);
        Assert.Null(job.PromptTokens);
        Assert.False(job.ReproTest);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task VerifyQuietAsync_runs_two_slots_in_parallel_without_writing_events()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-quiet");
        var paths = new DataPaths(data.Path);
        var wt = new WorktreeManager(repo.Git, Build.Reaper());
        var verifier = new JobVerifier(
            new Verifier(wt), wt, null!, Options.Create(new CapatazOptions()), paths);

        var results = await Task.WhenAll(
            verifier.VerifyQuietAsync("job-12345678", repo.Path, repo.InitialCommit, SlowPass, "a", CancellationToken.None),
            verifier.VerifyQuietAsync("job-12345678", repo.Path, repo.InitialCommit, SlowPass, "b", CancellationToken.None));

        Assert.All(results, r => Assert.True(r.Passed, string.Join('\n', r.OutputTail)));
    }
}
