using System.Net;
using System.Text.Json;
using Capataz.Cli;
using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Persistence;
using Capataz.Core.Stats;
using Capataz.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public sealed class GoldenTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    // Candidates must live outside the temp folder (temporary repositories are never offered), so they go under the
    // test output folder.
    private readonly List<string> _dirs = [];

    public void Dispose()
    {
        foreach (var dir in _dirs)
            TempDir.Delete(dir);
    }

    private string RepoDir()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, $"golden-repo-{Guid.NewGuid():N}"[..24]);
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        return dir;
    }

    private static (string Run, PairedCell Cell) C(string run, string task, bool? success, string? voided = null) =>
        (run, new PairedCell(task, GoldenService.Arm, $"{run}-{task}", success, 0, 0, voided));

    // ---- report ----

    [Fact]
    public void The_last_run_is_compared_with_the_previous_over_the_tasks_ended_in_both()
    {
        const string a = "golden-20261201-000000-000", b = "golden-20261202-000000-000";
        var report = GoldenService.Build(
        [
            C(a, "g1", true), C(a, "g2", true), C(a, "g3", true), C(a, "g4", false), C(a, "g7", true),
            C(b, "g1", true), C(b, "g2", false), C(b, "g3", false), C(b, "g4", true), C(b, "g5", true), C(b, "g6", null),
        ], 10);

        Assert.Equal((b, a), (report.Current!.Run, report.Previous!.Run));
        Assert.Equal((6, 5, 3, 1), (report.Current.Tasks, report.Current.Ended, report.Current.Approved, report.Current.Pending));
        Assert.Equal(4, report.Common);
        Assert.Equal(0.75, report.PreviousRate!.Value, 6);
        Assert.Equal(0.50, report.CurrentRate!.Value, 6);
        Assert.Equal(25, report.DropPoints!.Value, 6);
        Assert.True(report.Alert);
        var changes = report.Tasks.ToDictionary(t => t.Task, t => t.Change);
        Assert.Equal("passed", changes["g1"]);
        Assert.Equal("regressed", changes["g2"]);
        Assert.Equal("fixed", changes["g4"]);
        Assert.Equal("new", changes["g5"]);
        Assert.Equal("new", changes["g6"]);
        Assert.Equal("missing", changes["g7"]);
    }

    [Fact]
    public void A_small_drop_or_a_voided_job_raises_no_alert()
    {
        const string a = "golden-a", b = "golden-b";
        var cells = new List<(string, PairedCell)>();
        for (var i = 0; i < 20; i++)
        {
            cells.Add(C(a, $"g{i:00}", true));
            // One task of twenty fails now: a 5-point drop.
            cells.Add(C(b, $"g{i:00}", i != 0));
        }
        cells.Add(C(a, "gv", true));
        cells.Add(C(b, "gv", false, voided: "cancelled"));

        var report = GoldenService.Build(cells, 10);

        Assert.Equal(20, report.Common);
        Assert.Equal(5, report.DropPoints!.Value, 6);
        Assert.False(report.Alert);
        Assert.Equal(1, report.Current!.Voided);
        Assert.Equal("pending", report.Tasks.Single(t => t.Task == "gv").Change);
        Assert.True(GoldenService.Build(cells, 4).Alert);
    }

    [Fact]
    public void A_single_run_has_nothing_to_compare()
    {
        var report = GoldenService.Build([C("golden-a", "g1", true)], 10);
        Assert.Null(report.Previous);
        Assert.False(report.Alert);
        Assert.Null(GoldenService.Build([], 10).Current);
    }

    [Fact]
    public void The_acceptance_command_is_the_test_then_the_check()
    {
        var task = new GoldenTask("g1", "r", "abc", "p", "dotnet test");
        Assert.Equal("dotnet test", task.AcceptanceCommand);
        Assert.Equal("dotnet test && scripts/check.sh", (task with { CheckCommand = "scripts/check.sh" }).AcceptanceCommand);
        Assert.Equal("make lint", (task with { TestCommand = " ", CheckCommand = "make lint" }).AcceptanceCommand);
        Assert.Null((task with { TestCommand = null }).AcceptanceCommand);
    }

    // ---- init ----

    private static JobCreated Job(string repo, string prompt, string? test = "dotnet test", string commit = "c0ffee",
        bool question = false, PairedRun? paired = null, int? race = null) =>
        new(repo, prompt, test, null, ["fake"], "HEAD", commit, false, Question: question, Race: race, Paired: paired);

    private static async Task SeedJobAsync(IEventStore store, string id, JobCreated job, bool completed = true, string? verdict = null,
        bool merged = false)
    {
        var scope = new EventScope(id, null);
        await store.AppendAsync(id, JobEventTypes.JobCreated, job, scope);
        if (completed)
            await store.AppendAsync(id, JobEventTypes.JobCompleted, new JobCompleted(false, ["A"], ["b"], "capataz/x", "abc"), scope);
        else
            await store.AppendAsync(id, JobEventTypes.JobFailed, new JobFailed("tests failed", []), scope);
        if (merged)
            await store.AppendAsync(id, JobEventTypes.JobMerged, new JobMerged("abc", "test"), scope);
        if (verdict is not null)
            await store.AppendAsync(id, JobEventTypes.JobReviewed, new JobReviewed(verdict), scope);
    }

    [Fact]
    public async Task Init_offers_the_approved_changes_of_the_past_once_each_best_first()
    {
        using var env = await UsageEnv.CreateAsync(Now);
        var repo = RepoDir();
        var store = env.Store;
        await SeedJobAsync(store, "j1", Job(repo, "Add retries to the HTTP client"));
        env.Time.Now = Now.AddMinutes(1);
        await SeedJobAsync(store, "j2", Job(repo, "Rename the config loader"), merged: true);
        env.Time.Now = Now.AddMinutes(2);
        await SeedJobAsync(store, "j3", Job(repo, "Fix the date parser for leap years"), verdict: ReviewVerdicts.Correct);
        env.Time.Now = Now.AddMinutes(3);
        // Left out: failed, reviewed wrong, no test command, a question, a paired run, a race, a repository that is
        // gone, and the same request again.
        await SeedJobAsync(store, "x1", Job(repo, "Add a cache layer"), completed: false);
        await SeedJobAsync(store, "x2", Job(repo, "Add a logging middleware"), verdict: ReviewVerdicts.Wrong);
        await SeedJobAsync(store, "x3", Job(repo, "Add a health endpoint", test: null));
        await SeedJobAsync(store, "x4", Job(repo, "Explain the build", question: true));
        await SeedJobAsync(store, "x5", Job(repo, "Add metrics", paired: new PairedRun("golden-a", "g1", "golden")));
        await SeedJobAsync(store, "x6", Job(repo, "Add tracing", race: 2));
        await SeedJobAsync(store, "x7", Job(Path.Combine(repo, "gone"), "Add pagination"));
        env.Time.Now = Now.AddMinutes(4);
        await SeedJobAsync(store, "j4", Job(repo, "  Add retries to the HTTP client "));

        var dataDir = new TempDir("capataz-golden");
        try
        {
            var service = new GoldenService(store, new DataPaths(dataDir.Path), Options.Create(new CapatazOptions()));
            var set = await service.CandidatesAsync(10, default);

            Assert.Equal(["j3", "j2", "j4"], set.Tasks.Select(t => t.SourceJob));
            Assert.Equal(["g01", "g02", "g03"], set.Tasks.Select(t => t.Id));
            var first = set.Tasks[0];
            Assert.Equal((repo, "c0ffee", "dotnet test", GoldenService.DefaultAcceptance),
                (first.Repo, first.BaseRef, first.TestCommand, first.Acceptance));
            Assert.Null(first.Workers);
            Assert.Equal(["j3", "j2"], (await service.CandidatesAsync(2, default)).Tasks.Select(t => t.SourceJob));

            // Init writes the file once: a curated set is not replaced unless asked.
            var written = await service.InitAsync(2, false, default);
            Assert.Equal(Path.Combine(dataDir.Path, "golden.json"), written!.Path);
            Assert.Equal(2, service.Load()!.Tasks.Count);
            Assert.Null(await service.InitAsync(10, false, default));
            Assert.Equal(3, (await service.InitAsync(10, true, default))!.Set.Tasks.Count);
        }
        finally
        {
            dataDir.Dispose();
        }
    }

    // ---- the command, against a scripted server ----

    private static bool IsAbsent(JsonElement e, string name) =>
        !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null;

    private static GoldenReport EmptyReport => new(null, null, 0, null, null, null, 10, false, [], []);

    private static (CliRunner Runner, FakeCapatazHandler Server, StringWriter Out, StringWriter Err) Cli()
    {
        var server = new FakeCapatazHandler();
        server.Routes["GET health"] = _ => FakeCapatazHandler.Json(new { status = "ok", version = "1", pid = 1, workingSetBytes = 1 });
        var n = 0;
        server.Routes["POST jobs"] = _ => FakeCapatazHandler.Json(
            FakeCapatazHandler.Job($"job-{++n}", JobStatus.Preparing, terminal: false), HttpStatusCode.Accepted);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        return (new CliRunner(stdout, stderr, server), server, stdout, stderr);
    }

    [Fact]
    public async Task Run_creates_one_deferrable_tagged_job_per_task_on_its_base_commit()
    {
        var (runner, server, stdout, _) = Cli();
        server.Routes["GET golden"] = _ => FakeCapatazHandler.Json(new GoldenSet(
        [
            new GoldenTask("g01", "C:/repo", "abc123", "Add retries", "dotnet test", CheckCommand: "scripts/check.sh"),
            new GoldenTask("g02", "C:/repo", "def456", "Fix the parser", "dotnet test", Workers: ["codex"]),
        ]));
        server.Routes["GET golden/report"] = _ => FakeCapatazHandler.Json(EmptyReport);

        var code = await runner.RunAsync(["golden", "run"], default);

        Assert.Equal(0, code);
        var bodies = server.Requests.Where(r => r.Method == HttpMethod.Post && r.Path == "jobs")
            .Select(r => JsonDocument.Parse(r.Body).RootElement).ToList();
        Assert.Equal(2, bodies.Count);
        Assert.Equal("dotnet test && scripts/check.sh", bodies[0].GetProperty("testCommand").GetString());
        Assert.Equal("abc123", bodies[0].GetProperty("baseRef").GetString());
        Assert.True(bodies[0].GetProperty("deferrable").GetBoolean());
        Assert.False(bodies[0].GetProperty("escalateOnFailure").GetBoolean());
        Assert.True(IsAbsent(bodies[0], "allowedWorkers"));
        Assert.Equal(["codex"], bodies[1].GetProperty("allowedWorkers").EnumerateArray().Select(e => e.GetString()));
        var paired = bodies.Select(b => b.GetProperty("paired")).ToList();
        Assert.All(paired, p => Assert.StartsWith(GoldenService.RunPrefix, p.GetProperty("set").GetString()));
        Assert.Equal(paired[0].GetProperty("set").GetString(), paired[1].GetProperty("set").GetString());
        Assert.Equal(["g01", "g02"], paired.Select(p => p.GetProperty("task").GetString()));
        Assert.All(paired, p => Assert.Equal(GoldenService.Arm, p.GetProperty("arm").GetString()));
        Assert.Contains("2 jobs criados", stdout.ToString());
    }

    [Fact]
    public async Task Run_waits_for_a_run_still_going_and_needs_a_set()
    {
        var (runner, server, _, _) = Cli();
        server.Routes["GET golden"] = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        Assert.Equal(2, await runner.RunAsync(["golden", "run"], default));

        server.Routes["GET golden"] = _ => FakeCapatazHandler.Json(new GoldenSet([new GoldenTask("g01", "r", "abc", "p", "t")]));
        server.Routes["GET golden/report"] = _ => FakeCapatazHandler.Json(EmptyReport with
        {
            Current = new GoldenRun("golden-x", 1, 0, 0, 1, 0, 0),
        });
        Assert.Equal(2, await runner.RunAsync(["golden", "run"], default));
        Assert.DoesNotContain(server.Requests, r => r.Path == "jobs");
        Assert.Equal(0, await runner.RunAsync(["golden", "run", "--force", "--now"], default));
        var body = JsonDocument.Parse(server.BodyOf("POST", "jobs")!).RootElement;
        Assert.True(IsAbsent(body, "deferrable"));
    }

    [Fact]
    public async Task Report_exits_non_zero_with_a_warning_when_approval_drops_past_the_threshold()
    {
        var (runner, server, stdout, stderr) = Cli();
        var report = GoldenService.Build(
            [C("golden-a", "g1", true), C("golden-a", "g2", true), C("golden-b", "g1", true), C("golden-b", "g2", false)], 10);
        server.Routes["GET golden/report"] = _ => FakeCapatazHandler.Json(report);

        Assert.Equal(1, await runner.RunAsync(["golden", "report"], default));
        Assert.Contains("ALERTA", stderr.ToString());
        Assert.Contains("caiu 50 pts", stdout.ToString());
        Assert.Contains("g2: ok -> falha (regressed)", stdout.ToString());

        server.Routes["GET golden/report"] = _ => FakeCapatazHandler.Json(GoldenService.Build(
            [C("golden-a", "g1", true), C("golden-b", "g1", true)], 10));
        Assert.Equal(0, await runner.RunAsync(["golden", "report"], default));
    }

    [Fact]
    public async Task Init_does_not_replace_a_curated_set_without_force()
    {
        var (runner, server, _, _) = Cli();
        server.Routes["POST golden/init"] = _ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent("{\"title\":\"exists\"}", System.Text.Encoding.UTF8, "application/problem+json"),
        };

        Assert.Equal(2, await runner.RunAsync(["golden", "init", "--from-history", "30"], default));
        Assert.Equal(2, await runner.RunAsync(["golden", "init", "--from-history", "x"], default));
        Assert.Equal(2, await runner.RunAsync(["golden", "report", "--from-history", "3"], default));
    }

    // ---- end to end: history, init, two runs with a fake worker, report ----

    [Fact]
    public async Task A_regression_between_two_runs_is_reported()
    {
        var repoDir = RepoDir();
        var git = new GitClient();
        await git.RunCheckedAsync(repoDir, ["init", "-q", "-b", "main"]);
        await File.WriteAllTextAsync(Path.Combine(repoDir, "README.md"), "# Golden\n");
        await git.RunCheckedAsync(repoDir, ["add", "-A"]);
        await git.RunCheckedAsync(repoDir,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial"]);
        var commit = (await git.RunCheckedAsync(repoDir, ["rev-parse", "HEAD"])).Trim();

        using var factory = new CapatazFactory();
        // A failed acceptance fails at once: the repair ladder is not what is measured here.
        factory.Settings["Capataz:Repair:Rung1Attempts"] = "0";
        factory.Settings["Capataz:Repair:Rung2Attempts"] = "0";
        factory.Settings["Capataz:Repair:MaxClaudeCalls"] = "0";
        factory.CreateClient();
        const string test = "git cat-file -e HEAD:README.md";
        await SeedJobAsync(factory.Services.GetRequiredService<IEventStore>(), "hist-1",
            new JobCreated(repoDir, "Build the thing", test, null, ["fake"], "HEAD", commit, false));
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, factory.Server.CreateHandler());

        Assert.Equal(0, await runner.RunAsync(["golden", "init", "--from-history", "5"], default));
        var file = Path.Combine(factory.Paths.Root, "golden.json");
        var set = JsonSerializer.Deserialize<GoldenSet>(await File.ReadAllTextAsync(file), CapatazJson.Options)!;
        var task = Assert.Single(set.Tasks);
        Assert.Equal((commit, test), (task.BaseRef, task.TestCommand));
        // Curation: pin the fake worker, so the scripted lead plans it.
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(set with { Tasks = [task with { Workers = ["fake"] }] }, CapatazJson.Options));

        var golden = factory.Services.GetRequiredService<IGoldenService>();
        async Task<GoldenReport> RunAsync()
        {
            factory.Lead.Enqueue(new Plan([new Subtask("A", "Do A", "Do A", ["A.txt"], [], "A exists", "fake")], "A plan"));
            Assert.Equal(0, await runner.RunAsync(["golden", "run", "--now"], default));
            var deadline = DateTime.UtcNow + TestTimeouts.Flow;
            while (true)
            {
                var report = await golden.ReportAsync(default);
                if (report.Current is { Pending: 0, Ended: > 0 } || report.Current?.Voided > 0)
                    return report;
                Assert.True(DateTime.UtcNow < deadline, "the golden run did not end");
                await Task.Delay(100);
            }
        }

        factory.Lead.Reset();
        factory.ResetWorkers();
        var first = await RunAsync();
        Assert.Equal((1, 1), (first.Current!.Ended, first.Current.Approved));
        Assert.Null(first.Previous);
        Assert.Equal(0, await runner.RunAsync(["golden", "report"], default));

        // The criterion now also asks for a file no run writes: the task regresses.
        await File.WriteAllTextAsync(file, JsonSerializer.Serialize(
            set with { Tasks = [task with { Workers = ["fake"], CheckCommand = "git cat-file -e HEAD:never.txt" }] }, CapatazJson.Options));
        var second = await RunAsync();
        Assert.Equal((1, 0), (second.Current!.Ended, second.Current.Approved));
        Assert.True(second.Alert);
        Assert.Equal("regressed", Assert.Single(second.Tasks).Change);

        Assert.Equal(1, await runner.RunAsync(["golden", "report"], default));
        Assert.Contains("ALERTA", stderr.ToString());
    }
}
