using Capataz.Core.Events;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace Capataz.Tests;

/// <summary>VerifyEachWave: the merged verifyAlone=false subtasks of a wave are checked before the next wave starts.</summary>
public class WaveVerificationTests
{
    // Wave 1: A and B (verifyAlone=false) run in parallel; wave 2: C needs both.
    private static Plan WavePlan() => new(
    [
        new Subtask("A", "A", "Do A", ["a.txt"], [], "a.txt exists", "fake-a", VerifyAlone: false),
        new Subtask("B", "B", "Do B", ["b.txt"], [], "b.txt exists", "fake-b", VerifyAlone: false),
        new Subtask("C", "C", "Do C", ["c.txt"], ["A", "B"], "c.txt exists", "fake-c"),
    ], "Two waves");

    private const string Passing = "git cat-file -e HEAD:README.md";

    private static async Task<(JobState Job, List<WaveVerified> Checks)> RunAsync(bool verifyEachWave, string buildCommand)
    {
        using var factory = new CapatazFactory();
        factory.Settings["Capataz:VerifyEachWave"] = verifyEachWave ? "true" : "false";
        factory.Settings["Capataz:VerifyOnlyAtEnd"] = "false";
        var client = factory.CreateClient();
        using var repo = await TempGitRepo.CreateAsync();
        factory.Lead.Enqueue(WavePlan());

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Build the thing",
            testCommand = Passing,
            buildCommand,
            allowedWorkers = new[] { "fake-a", "fake-b", "fake-c" },
        });
        var job = await client.WaitForJobTerminalAsync(created.Id);
        var events = await factory.Services.GetRequiredService<IEventStore>().ReadJobAsync(created.Id);
        var checks = events.Where(e => e.Type == JobEventTypes.WaveVerified).Select(e => e.GetPayload<WaveVerified>()).ToList();
        return (job, checks);
    }

    [Fact]
    public void Levels_follow_the_dependency_depth()
    {
        var levels = WaveVerifier.Levels(new Plan(
        [
            new Subtask("A", "A", "", [], [], "", "w"),
            new Subtask("B", "B", "", [], ["A"], "", "w"),
            new Subtask("C", "C", "", [], [], "", "w"),
            new Subtask("D", "D", "", [], ["B", "C"], "", "w"),
        ]));

        Assert.Equal(0, levels["A"]);
        Assert.Equal(1, levels["B"]);
        Assert.Equal(0, levels["C"]);
        Assert.Equal(2, levels["D"]);
    }

    [Fact]
    public async Task A_failing_wave_stops_the_job_before_the_next_wave_starts()
    {
        // Fails only once both a.txt and b.txt are in the checked commit: each subtask alone would pass.
        var build = "git cat-file -e HEAD:a.txt && git cat-file -e HEAD:b.txt && exit 1 || exit 0";

        var (job, checks) = await RunAsync(verifyEachWave: true, build);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(JobScheduler.WaveVerifyFailed, job.FailureKind);
        Assert.Contains("wave 1 check", job.Reason);
        var check = Assert.Single(checks);
        Assert.Equal(1, check.Wave);
        Assert.Equal(["A", "B"], check.Subtasks.Order());
        Assert.False(check.Passed);
        var c = job.Subtasks.Single(s => s.Id == "C");
        Assert.Equal(SubtaskStatus.Skipped, c.Status);
        Assert.Null(c.TaskId); // never started
    }

    [Fact]
    public async Task A_passing_wave_lets_the_next_wave_run()
    {
        var (job, checks) = await RunAsync(verifyEachWave: true, Passing);

        Assert.True(job.Status == JobStatus.Completed, job.Reason);
        var check = Assert.Single(checks);
        Assert.True(check.Passed);
        Assert.Null(check.Skipped);
        Assert.NotNull(check.Commit);
    }

    [Fact]
    public async Task Off_by_default_verifyAlone_false_subtasks_wait_for_the_integration()
    {
        var build = "git cat-file -e HEAD:a.txt && git cat-file -e HEAD:b.txt && exit 1 || exit 0";

        var (job, checks) = await RunAsync(verifyEachWave: false, build);

        Assert.Empty(checks);
        // C merges A and B and builds them together: the combination is caught there, after C was paid for.
        Assert.NotNull(job.Subtasks.Single(s => s.Id == "C").TaskId);
    }
}
