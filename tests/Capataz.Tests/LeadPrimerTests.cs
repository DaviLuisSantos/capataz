using Capataz.Core;
using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class LeadPrimerTests
{
    private const string PlanJson =
        "{\"summary\":\"s\",\"subtasks\":[{\"id\":\"T1\",\"title\":\"t\",\"description\":\"d\",\"files\":[\"a.cs\"],\"dependsOn\":[],\"acceptance\":\"ok\",\"worker\":\"dsh\"}]}";

    // The fake CLI logs every call; a call with --resume answers the plan with the primer's cost included (as the
    // real CLI does), any other call answers as a primer.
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
                "@echo off\r\nsetlocal\r\necho %* >> \"%~dp0calls.txt\"\r\nmore > \"%~dp0stdin-last.txt\"\r\n" +
                "type \"%~dp0stdin-last.txt\" >> \"%~dp0stdin-all.txt\"\r\necho ---->> \"%~dp0stdin-all.txt\"\r\n" +
                "echo %* | findstr /C:\"--resume\" >nul && (type \"%~dp0fork.json\" & exit /b 0)\r\n" +
                "echo %* | findstr /C:\"--no-session-persistence\" >nul && (type \"%~dp0plain.json\" & exit /b 0)\r\n" +
                "type \"%~dp0primer.json\"\r\n");
        }
        else
        {
            exe = Path.Combine(dir.Path, "fake-claude.sh");
            await File.WriteAllTextAsync(exe,
                "#!/bin/sh\nd=$(dirname \"$0\")\necho \"$@\" >> \"$d/calls.txt\"\ncat > \"$d/stdin-last.txt\"\n" +
                "cat \"$d/stdin-last.txt\" >> \"$d/stdin-all.txt\"\necho ---- >> \"$d/stdin-all.txt\"\n" +
                "case \"$*\" in *--resume*) cat \"$d/fork.json\"; exit 0;; esac\n" +
                "case \"$*\" in *--no-session-persistence*) cat \"$d/plain.json\"; exit 0;; esac\n" +
                "cat \"$d/primer.json\"\n");
            File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return exe;
    }

    private static LeadRequest Request(string repo, string prompt = "Add a Slug.Truncate method") =>
        new(repo, prompt, ["dsh", "codex"], "dotnet build", null, RepoMap: "src/a.cs\nsrc/b.cs");

    private static string[] Calls(TempDir dir) =>
        File.ReadAllLines(Path.Combine(dir.Path, "calls.txt")).Where(l => l.Trim().Length > 0).ToArray();

    [Fact]
    public async Task First_job_creates_the_primer_and_later_jobs_fork_it_without_its_cost()
    {
        using var dir = new TempDir("capataz-primer");
        var exe = await WriteFake(dir);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, Primer = true, TimeoutSeconds = 30 });

        var first = await lead.PlanAsync(Request(repo), CancellationToken.None);
        var second = await lead.PlanAsync(Request(repo, "Add a Slug.Pad method"), CancellationToken.None);

        Assert.NotNull(first.Plan);
        Assert.NotNull(second.Plan);
        var calls = Calls(dir);
        Assert.Equal(3, calls.Length); // one primer, two forks
        Assert.DoesNotContain("--resume", calls[0]);
        Assert.DoesNotContain("--no-session-persistence", calls[0]);
        Assert.Contains("--max-turns 1", calls[0]);
        Assert.All(calls[1..], c => Assert.Contains("--resume primer-1 --fork-session", c));
        Assert.All(calls[1..], c => Assert.Contains("--no-session-persistence", c));
        // The creating job carries the primer's cost (inside the fork's total); the next one only its own share.
        Assert.Equal(0.26m, first.Usage.CostUsd);
        Assert.Equal(0.06m, second.Usage.CostUsd);

        var stdin = File.ReadAllText(Path.Combine(dir.Path, "stdin-all.txt")).Split("----");
        Assert.Contains("Repository map", stdin[0]);
        Assert.DoesNotContain("Job:", stdin[0]);
        Assert.DoesNotContain("Repository map", stdin[1]);
        Assert.Contains("Add a Slug.Truncate method", stdin[1]);
        Assert.Contains("Add a Slug.Pad method", stdin[2]);
    }

    [Fact]
    public async Task Off_by_default_and_without_a_repository_map()
    {
        using var dir = new TempDir("capataz-primer-off");
        var exe = await WriteFake(dir);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;

        await new ClaudeLead(new LeadOptions { Executable = exe, TimeoutSeconds = 30 }).PlanAsync(Request(repo), CancellationToken.None);
        await new ClaudeLead(new LeadOptions { Executable = exe, Primer = true, TimeoutSeconds = 30 })
            .PlanAsync(Request(repo) with { RepoMap = null }, CancellationToken.None);

        Assert.All(Calls(dir), c => Assert.DoesNotContain("--resume", c));
        Assert.Equal(2, Calls(dir).Length);
    }

    [Fact]
    public async Task A_lost_primer_session_falls_back_to_a_plain_call()
    {
        using var dir = new TempDir("capataz-primer-lost");
        var exe = await WriteFake(dir, missingSession: true);
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        var lead = new ClaudeLead(new LeadOptions { Executable = exe, Primer = true, TimeoutSeconds = 30 });

        var result = await lead.PlanAsync(Request(repo), CancellationToken.None);

        Assert.NotNull(result.Plan);
        var calls = Calls(dir);
        Assert.Equal(3, calls.Length); // primer, failed fork, plain call
        Assert.DoesNotContain("--resume", calls[2]);
        Assert.Contains("Repository map", File.ReadAllText(Path.Combine(dir.Path, "stdin-last.txt")));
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
    public async Task Primers_expire_and_concurrent_jobs_share_one()
    {
        var time = new Clock();
        var primers = new LeadPrimers(time);
        var made = 0;
        async Task<LeadPrimers.Entry?> Create() { Interlocked.Increment(ref made); await Task.Delay(50); return new("s" + made, 0.1m, default); }

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => primers.GetOrCreateAsync("k", Create, TimeSpan.FromMinutes(50))));
        Assert.Equal(1, made);
        Assert.Single(results, r => r.Created);
        time.Now += TimeSpan.FromMinutes(51);
        var again = await primers.GetOrCreateAsync("k", Create, TimeSpan.FromMinutes(50));
        Assert.True(again.Created);
        Assert.Equal(2, made);
    }

    /// <summary>Real CLI (CAPATAZ_REAL=1): the second plan reads the primed prefix from the cache.</summary>
    [RealFact]
    public async Task Real_primer_makes_the_next_plan_read_the_prefix_from_cache()
    {
        using var dir = new TempDir("capataz-primer-real");
        var repo = Directory.CreateDirectory(Path.Combine(dir.Path, "repo")).FullName;
        await File.WriteAllTextAsync(Path.Combine(repo, "calc.py"), "def soma(a, b):\n    return a - b\n");
        var map = string.Join("\n", Enumerable.Range(0, 1500).Select(i => $"src/module{i / 40}/file{i}.py  def handler_{i}(request, context) -> Response"));
        var lead = new ClaudeLead(new LeadOptions { Primer = true, TimeoutSeconds = 300 });
        LeadRequest Req(string p) => new(repo, p, ["codex"], null, null, RepoMap: map);

        var first = await lead.PlanAsync(Req("Fix soma in calc.py so it adds."), CancellationToken.None);
        var second = await lead.PlanAsync(Req("Add a docstring to soma in calc.py."), CancellationToken.None);

        Assert.NotNull(second.Plan);
        var t = second.Usage.Tokens!;
        Assert.True(t.CachedInputTokens > 20_000, $"cache read {t.CachedInputTokens}, write {t.CacheWriteInputTokens}; first cost {first.Usage.CostUsd}, second {second.Usage.CostUsd}");
        Assert.True(t.CacheWriteInputTokens < t.CachedInputTokens / 4, $"cache read {t.CachedInputTokens}, write {t.CacheWriteInputTokens}");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
