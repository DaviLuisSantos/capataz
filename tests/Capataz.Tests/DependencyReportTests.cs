using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class DependencyReportTests
{
    [Fact]
    public async Task Report_reaches_only_the_direct_dependent()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var runner = new StubRunner(id => $"report of {id}");
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, paths: h.Paths);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Do it", configure: j => j with
        {
            SkipPlan = true,
            AllowedWorkers = ["fake"],
        });
        var plan = new Plan(
        [
            new Subtask("s1", "First", "Do it", [], [], "done", "fake"),
            new Subtask("s2", "Second", "Do it", [], ["s1"], "done", "fake"),
            new Subtask("s3", "Third", "Do it", [], ["s2"], "done", "fake"),
        ]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Null(runner.Requests["s1"].DependencyReports);
        Assert.Contains("### s1: First", runner.Requests["s2"].DependencyReports);
        Assert.Contains("report of s1", runner.Requests["s2"].DependencyReports);
        Assert.Contains("### s2: Second", runner.Requests["s3"].DependencyReports);
        Assert.Contains("report of s2", runner.Requests["s3"].DependencyReports);
        Assert.DoesNotContain("report of s1", runner.Requests["s3"].DependencyReports);
        Assert.DoesNotContain("s1", runner.Requests["s3"].DependencyReports);

        Assert.DoesNotContain("## Reports of the subtasks yours depends on", SubtaskPrompt.Build(runner.Requests["s1"]));
        Assert.DoesNotContain(
            "## Reports of the subtasks yours depends on",
            SubtaskPrompt.Build(runner.Requests["s1"] with { DependencyReports = "   \n\t " }));
        Assert.Contains("## Reports of the subtasks yours depends on", SubtaskPrompt.Build(runner.Requests["s2"]));
    }

    [Fact]
    public async Task Report_over_800_chars_keeps_tail_and_blank_is_omitted()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync();
        var longReport = "HEAD-" + new string('x', 820) + "-TAIL";
        var runner = new StubRunner(id => id switch
        {
            "s1" => longReport,
            "s2" => "   \n\t  ",
            _ => "ok",
        });
        var scheduler = Build.JobScheduler(runner, h.Store, h.Repair, h.Guard, h.Policy, paths: h.Paths);
        var (jobId, job) = await h.CreateJobAsync(repo, prompt: "Do it", configure: j => j with
        {
            SkipPlan = true,
            AllowedWorkers = ["fake"],
        });
        var plan = new Plan(
        [
            new Subtask("s1", "First", "Do it", [], [], "done", "fake"),
            new Subtask("s2", "Second", "Do it", [], ["s1"], "done", "fake"),
            new Subtask("s3", "Third", "Do it", [], ["s2"], "done", "fake"),
        ]);

        var result = await scheduler.RunAsync(jobId, plan, job, 60, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(result.Succeeded, result.FailureReason);
        Assert.Equal($"### s1: First\n...{longReport[^800..]}", runner.Requests["s2"].DependencyReports);
        Assert.DoesNotContain("HEAD-", runner.Requests["s2"].DependencyReports);
        Assert.Null(runner.Requests["s3"].DependencyReports);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task QueuedSubtaskRunner_populates_report_and_changed_files()
    {
        using var repo = await TempGitRepo.CreateAsync();
        await using var h = await CoreHarness.CreateAsync(extraWorkers: new FakeWorkerOptions
        {
            Name = "fake-report",
            FileName = "out.txt",
            FinalMessage = "Done with out.txt.\nSTATUS: complete",
        });
        var (jobId, _) = await h.CreateJobAsync(repo, configure: j => j with { AllowedWorkers = ["fake-report"] });
        var runner = new QueuedSubtaskRunner(h.Store, h.Queue, h.Tasks, h.Hub);
        var request = new SubtaskRunRequest(
            jobId,
            new Subtask("s1", "First", "Write out.txt", ["out.txt"], [], "done", "fake-report"),
            repo.Path,
            "Write out.txt",
            "HEAD",
            repo.InitialCommit,
            JobScheduler.BranchName(jobId, "s1"),
            [],
            null,
            60);

        var outcome = await runner.RunAsync(request, CancellationToken.None).WaitAsync(TestTimeouts.Flow);

        Assert.True(outcome.Succeeded, outcome.Reason);
        Assert.Equal("Done with out.txt.", outcome.Report);
        Assert.Equal(["out.txt"], outcome.ChangedFiles);
    }

    private sealed class StubRunner(Func<string, string?> reportFor) : ISubtaskRunner
    {
        public Dictionary<string, SubtaskRunRequest> Requests { get; } = [];

        public Task<SubtaskOutcome> RunAsync(SubtaskRunRequest request, CancellationToken ct)
        {
            var id = request.Subtask.Id;
            Requests[id] = request;
            return Task.FromResult(new SubtaskOutcome(id, "t", true, null, null, Report: reportFor(id)));
        }
    }
}
