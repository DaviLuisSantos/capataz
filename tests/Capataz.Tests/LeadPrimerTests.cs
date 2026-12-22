using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class LeadPrimerTests
{
    private const string PlanJson =
        "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";

    // The fake CLI logs every call, in files per kind (the plain plan and the primer run at the same time): a call with
    // --resume ("fork") answers the plan with the primer's cost included (as the real CLI does), another one with
    // --no-session-persistence ("plain") answers a plan, and any other call answers as a primer.
    private static async Task<string> WriteFake(TempDir dir, bool missingSession = false)
    {
        var primer = "{\"type\":\"result\",\"is_error\":false,\"session_id\":\"primer-1\",\"total_cost_usd\":0.20,\"result\":\"ok\"}";
        var fork = missingSession
            ? "{\"type\":\"result\",\"is_error\":true,\"result\":\"No conversation found with session ID: primer-1\"}"
            : "{\"type\":\"result\",\"is_error\":false,\"session_id\":\"fork\",\"total_cost_usd\":0.26,\"structured_output\":" + PlanJson + "}";
        var plain = "{\"type\":\"result\",\"is_error\":false,\"total_cost_usd\":0.11,\"structured_output\":" + PlanJson + "}";
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "primer.json"), primer);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "fork.json"), fork);
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "plain.json"), plain);
        string exe;
        if (OperatingSystem.IsWindows())
        {
            exe = Path.Combine(dir.Path, "fake-claude.cmd");
            await File.WriteAllTextAsync(exe,
                "@echo off\r\nsetlocal\r\nset \"kind=primer\"\r\n" +
                "echo %* | findstr /C:\"--no-session-persistence\" >nul && set \"kind=plain\"\r\n" +
                "echo %* | findstr /C:\"--resume\" >nul && set \"kind=fork\"\r\n" +
                "echo %* >> \"%~dp0calls-%kind%.txt\"\r\nmore >> \"%~dp0stdin-%kind%.txt\"\r\n" +
                "type \"%~dp0%kind%.json\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\nkind=primer\n" +
                "case \"$*\" in *--no-session-persistence*) kind=plain;; esac\n" +
                "case \"$*\" in *--resume*) kind=fork;; esac\n" +
                "echo \"$@\" >> \"$d/calls-$kind.txt\"\ncat >> \"$d/stdin-$kind.txt\"\ncat \"$d/$kind.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static LeadRequest Request(string repo, string prompt = "Add a Slug.Truncate method") =>
        new(repo, prompt, ["dsh", "codex"], "dotnet build", null, RepoMap: "src/a.cs\nsrc/b.cs");

    private static string[] Calls(TempDir dir, string kind) =>
        File.ReadAllLines(Path.Combine(dir.Path, $"calls-{kind}.txt")).Where(l => l.Trim().Length > 0).ToArray();

    private static string Stdin(TempDir dir, string kind) => File.ReadAllText(Path.Combine(dir.Path, $"stdin-{kind}.txt"));

    [Fact]
    [Trait("Category", "Slow")]
    public async Task First_job_warms_the_primer_and_later_jobs_fork_it_with_its_cost_charged_once()
    {
        using var dir = new TempDir("capataz-primer");
        var exe = await WriteFake(dir);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var lead = Build.ClaudeLead(new LeadOptions { Executable = exe, Primer = true, TimeoutSeconds = 30 });

        var first = await lead.PlanAsync(Request(repo), CancellationToken.None);
        await lead.PrimersWarmed();
        var second = await lead.PlanAsync(Request(repo, "Add a Slug.Pad method"), CancellationToken.None);
        var third = await lead.PlanAsync(Request(repo, "Add a Slug.Trim method"), CancellationToken.None);

        Assert.NotNull(first.Plan);
        Assert.NotNull(second.Plan);
        Assert.NotNull(third.Plan);
        var primer = Assert.Single(Calls(dir, "primer"));
        Assert.Contains("--max-turns 1", primer);
        Assert.DoesNotContain("--resume", Assert.Single(Calls(dir, "plain")));
        var forks = Calls(dir, "fork");
        Assert.Equal(2, forks.Length);
        Assert.All(forks, c => Assert.Contains("--resume primer-1 --fork-session", c));
        Assert.All(forks, c => Assert.Contains("--no-session-persistence", c));
        // The first fork carries the primer's cost (inside its total); the next one only its own share.
        Assert.Equal(0.11m, first.Usage.CostUsd);
        Assert.Equal(0.26m, second.Usage.CostUsd);
        Assert.Equal(0.06m, third.Usage.CostUsd);

        Assert.Contains("Repository map", Stdin(dir, "primer"));
        Assert.DoesNotContain("Job:", Stdin(dir, "primer"));
        Assert.Contains("Repository map", Stdin(dir, "plain"));
        Assert.Contains("Add a Slug.Truncate method", Stdin(dir, "plain"));
        Assert.DoesNotContain("Repository map", Stdin(dir, "fork"));
        Assert.Contains("Add a Slug.Pad method", Stdin(dir, "fork"));
        Assert.Contains("Add a Slug.Trim method", Stdin(dir, "fork"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_lost_primer_session_falls_back_to_a_plain_call()
    {
        using var dir = new TempDir("capataz-primer-lost");
        var exe = await WriteFake(dir, missingSession: true);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var lead = Build.ClaudeLead(new LeadOptions { Executable = exe, Primer = true, TimeoutSeconds = 30 });

        await lead.PlanAsync(Request(repo), CancellationToken.None);
        await lead.PrimersWarmed();
        var result = await lead.PlanAsync(Request(repo, "Add a Slug.Pad method"), CancellationToken.None);

        Assert.NotNull(result.Plan);
        Assert.Single(Calls(dir, "primer"));
        Assert.Single(Calls(dir, "fork")); // the failed one
        Assert.Equal(2, Calls(dir, "plain").Length);
        Assert.Contains("Add a Slug.Pad method", Stdin(dir, "plain"));
    }

    [Fact]
    public void Prefix_and_job_part_make_the_whole_prompt()
    {
        var request = Request("/repo") with { PriorFailure = "boom" };
        Assert.Equal(LeadPrompt.Build(request), LeadPrompt.StablePrefix(request) + LeadPrompt.JobPart(request));
        Assert.DoesNotContain("boom", LeadPrompt.StablePrefix(request));
        Assert.Equal(LeadPrompt.StablePrefix(request), LeadPrompt.StablePrefix(Request("/other", "another job")));
    }

    [Fact]
    public async Task TryGet_returns_null_while_the_primer_is_being_created()
    {
        var primers = new LeadPrimers();
        var gate = new TaskCompletionSource<LeadPrimers.Entry?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ttl = TimeSpan.FromMinutes(50);

        primers.WarmInBackground("k", () => gate.Task, ttl);
        Assert.Null(primers.TryGet("k", ttl));

        gate.SetResult(new("s1", 0.1m, default));
        await primers.Warming("k")!;
        Assert.Equal("s1", primers.TryGet("k", ttl)?.SessionId);
    }

    [Fact]
    public async Task Warm_in_background_creates_once()
    {
        var time = new Clock();
        var primers = new LeadPrimers(time);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var made = 0;
        async Task<LeadPrimers.Entry?> Create()
        {
            var n = Interlocked.Increment(ref made);
            await gate.Task;
            return new("s" + n, 0.1m, default);
        }
        var ttl = TimeSpan.FromMinutes(50);

        primers.WarmInBackground("k", Create, ttl);
        primers.WarmInBackground("k", Create, ttl);
        gate.SetResult();
        await primers.WhenIdle();
        primers.WarmInBackground("k", Create, ttl); // alive: nothing to do
        Assert.Equal(1, made);

        time.Now += TimeSpan.FromMinutes(51);
        Assert.Null(primers.TryGet("k", ttl));
        primers.WarmInBackground("k", Create, ttl);
        await primers.WhenIdle();
        Assert.Equal(2, made);
        Assert.Equal("s2", primers.TryGet("k", ttl)?.SessionId);
    }

    [Fact]
    public void Only_the_first_fork_takes_the_charge()
    {
        var primers = new LeadPrimers();
        var entry = new LeadPrimers.Entry("s1", 0.2m, default);

        Assert.True(primers.TakeCharge(entry));
        Assert.False(primers.TakeCharge(entry));
    }

    /// <summary>Real CLI (CAPATAZ_REAL=1): the second plan reads the primed prefix from the cache.</summary>
    [RealFact]
    public async Task Real_primer_makes_the_next_plan_read_the_prefix_from_cache()
    {
        using var dir = new TempDir("capataz-primer-real");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repo, "calc.py"), "def soma(a, b):\n    return a - b\n");
        var map = string.Join("\n", Enumerable.Range(0, 1500).Select(i => $"src/module{i / 40}/file{i}.py  def handler_{i}(request, context) -> Response"));
        var lead = Build.ClaudeLead(new LeadOptions { Primer = true, TimeoutSeconds = 300 });
        LeadRequest Req(string p) => new(repo, p, ["codex"], null, null, RepoMap: map);

        var first = await lead.PlanAsync(Req("Fix soma in calc.py so it adds."), CancellationToken.None);
        await lead.PrimersWarmed();
        var second = await lead.PlanAsync(Req("Add a docstring to soma in calc.py."), CancellationToken.None);

        Assert.NotNull(second.Plan);
        var t = second.Usage.Tokens!;
        Assert.True(t.CachedInputTokens > 20_000, $"cache read {t.CachedInputTokens}, write {t.CacheWriteInputTokens}; first cost {first.Usage.CostUsd}, second {second.Usage.CostUsd}");
        Assert.True(t.CacheWriteInputTokens < t.CachedInputTokens / 4, $"cache read {t.CachedInputTokens}, write {t.CacheWriteInputTokens}");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = UsageEnv.Utc(2026, 1, 1);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
