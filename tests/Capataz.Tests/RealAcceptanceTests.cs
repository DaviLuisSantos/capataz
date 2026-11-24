using System.Diagnostics;
using System.Net;
using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Capataz.Tests;

/// <summary>Skips itself unless CAPATAZ_REAL=1; these tests spend real money and need real CLIs.</summary>
public sealed class RealFactAttribute : FactAttribute
{
    public const string EnvVar = "CAPATAZ_REAL";

    public RealFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnvVar) != "1")
            Skip = $"Real acceptance test; set {EnvVar}=1 to run (uses real, paid CLIs).";
    }
}

/// <summary>
/// Manual acceptance against the real Claude / DSH / Codex CLIs. Optional env: CAPATAZ_REAL_REPO (source repo, default the
/// M0 test repo), CAPATAZ_REAL_TEST_COMMAND, CAPATAZ_REAL_WORKERS (comma list, default "dsh"), CAPATAZ_DSH, CAPATAZ_CLAUDE,
/// CAPATAZ_CODEX (executables). Nothing here prints environment variables or secrets.
/// </summary>
public class RealAcceptanceTests(ITestOutputHelper output)
{
    private static string SourceRepo =>
        Environment.GetEnvironmentVariable("CAPATAZ_REAL_REPO")
        ?? Path.Combine(Path.GetTempPath(), "capataz-m0", "repo");

    private static string[] RealWorkers =>
        (Environment.GetEnvironmentVariable("CAPATAZ_REAL_WORKERS") ?? "dsh").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string RealTestCommand => Environment.GetEnvironmentVariable("CAPATAZ_REAL_TEST_COMMAND") ?? "dotnet test";

    // Fails while any tracked file contains the marker; the broken worker writes it.
    private const string Marker = "BROKEN_MARKER";
    private const string NoMarkerCheck = $"git grep -q {Marker} && exit 1 || exit 0";

    private sealed class RealFactory : WebApplicationFactory<Program>
    {
        private readonly TempDir _data = new("capataz-real");
        private readonly bool _fakeLead;
        private readonly bool _repairScenario;

        public RealFactory(bool fakeLead, bool repairScenario = false)
        {
            _fakeLead = fakeLead;
            _repairScenario = repairScenario;
        }

        public FakeLead Lead { get; } = new();
        public DataPaths Paths => Services.GetRequiredService<DataPaths>();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("Capataz:DataDirectory", _data.Path);
            builder.UseSetting("Capataz:MaxConcurrency", "2");
            Pass(builder, "CAPATAZ_DSH", "Capataz:Dsh:Executable");
            Pass(builder, "CAPATAZ_CODEX", "Capataz:CodexExecutable");
            Pass(builder, "CAPATAZ_CLAUDE", "Capataz:Lead:Executable");
            Pass(builder, "CAPATAZ_CLAUDE", "Capataz:ClaudeWorker:Executable");
            if (_repairScenario)
                builder.UseSetting("Capataz:Repair:Rung1Worker", "fake-noop"); // rung 1 changes nothing, so it fails.

            builder.ConfigureServices(services =>
            {
                if (_fakeLead)
                    services.AddSingleton<ILead>(Lead);
                if (_repairScenario)
                {
                    // Subtask worker that breaks the build, and a rung-1 worker that cannot fix it.
                    services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-break", FileName = "Broken.cs", Content = Marker }));
                    services.AddSingleton<IWorker>(new FakeWorker(new FakeWorkerOptions { Name = "fake-noop", MakeChanges = false }));
                }
            });
        }

        private static void Pass(IWebHostBuilder builder, string env, string key)
        {
            if (Environment.GetEnvironmentVariable(env) is { Length: > 0 } value)
                builder.UseSetting(key, value);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                _data.Dispose();
        }
    }

    [RealFact]
    public async Task Happy_path_with_real_lead_and_real_workers()
    {
        using var repo = await CopyRepoAsync();
        using var factory = new RealFactory(fakeLead: false);
        var client = factory.CreateClient();
        using var sampler = new MemorySampler();
        var sw = Stopwatch.StartNew();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Add a small, well-tested helper to the library and keep the existing tests passing.",
            testCommand = RealTestCommand,
            allowedWorkers = RealWorkers,
        });
        var job = await client.WaitForJobAsync(created.Id, j => j.IsTerminal, timeoutSeconds: 40 * 60);
        sw.Stop();

        Report("happy-path", job, sw.Elapsed, sampler);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.False(string.IsNullOrEmpty(job.IntegrationBranch));
        Assert.False(string.IsNullOrWhiteSpace(await client.GetJobDiffAsync(job.Id)));
    }

    [RealFact]
    public async Task Repair_escalates_to_the_real_claude_worker()
    {
        using var repo = await CopyRepoAsync();
        using var factory = new RealFactory(fakeLead: true, repairScenario: true);
        factory.Lead.Enqueue(new Plan(
            [new Subtask("A", "Break", "Create Broken.cs", ["Broken.cs"], [], "Broken.cs has no BROKEN_MARKER", "fake-break")],
            "Plan that starts broken"));
        var client = factory.CreateClient();
        using var sampler = new MemorySampler();
        var sw = Stopwatch.StartNew();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = $"Create Broken.cs. Later: the repository must not contain the text {Marker} in any file.",
            testCommand = NoMarkerCheck,
            buildCommand = NoMarkerCheck,
            allowedWorkers = new[] { "fake-break", "fake-noop" },
        });
        var job = await client.WaitForJobAsync(created.Id, j => j.IsTerminal, timeoutSeconds: 20 * 60);
        sw.Stop();

        Report("repair", job, sw.Elapsed, sampler);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.True(job.CostByRole.Escalation > 0m, "Expected the real Claude worker to have been paid for.");
    }

    [RealFact]
    public async Task Cancelling_kills_the_real_worker_and_removes_worktrees()
    {
        using var repo = await CopyRepoAsync();
        using var factory = new RealFactory(fakeLead: true);
        factory.Lead.Enqueue(new Plan(
            [new Subtask("A", "Long task", "Do a long task", ["Long.cs"], [], "Long.cs exists", "dsh")], "Long plan"));
        var client = factory.CreateClient();
        var before = DescendantPids();

        var created = await client.CreateJobAsync(new
        {
            repoPath = repo.Path,
            prompt = "Write a long, thorough implementation with many files and tests.",
            testCommand = RealTestCommand,
            allowedWorkers = new[] { "dsh" },
        });
        await client.WaitForJobAsync(created.Id, j => j.Subtasks.Any(s => s.Status == SubtaskStatus.Running), timeoutSeconds: 120);
        await Task.Delay(TimeSpan.FromSeconds(10)); // let the real process get going.
        var during = DescendantPids().Except(before).ToList();
        output.WriteLine($"Descendant processes spawned while running: {during.Count}");
        Assert.NotEmpty(during); // otherwise the checks below prove nothing.

        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsync($"/jobs/{created.Id}/cancel", null)).StatusCode);
        var job = await client.WaitForJobTerminalAsync(created.Id);
        Assert.Equal(JobStatus.Cancelled, job.Status);

        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && (AlivePids(during).Any() || Directory.EnumerateDirectories(factory.Paths.WorktreesDirectory).Any()))
            await Task.Delay(500);

        Assert.Empty(AlivePids(during));
        Assert.Empty(Directory.EnumerateDirectories(factory.Paths.WorktreesDirectory));
    }

    private void Report(string name, JobState job, TimeSpan elapsed, MemorySampler sampler)
    {
        var c = job.CostByRole;
        output.WriteLine($"[{name}] status={job.Status} duration={elapsed.TotalSeconds:F0}s peakRam={sampler.PeakBytes / (1024 * 1024)}MB");
        output.WriteLine($"[{name}] cost total={job.EstimatedCostUsd:F4} lead={c.Lead:F4} workers={c.Workers:F4} repair={c.Repair:F4} escalation={c.Escalation:F4} USD");
        if (job.FailureKind is not null)
            output.WriteLine($"[{name}] failureKind={job.FailureKind}");
    }

    /// <summary>All live descendants of this process (the server runs in-process), from the Win32 process table.</summary>
    private static HashSet<int> DescendantPids()
    {
        var psi = new ProcessStartInfo("powershell", "-NoProfile -Command \"Get-CimInstance Win32_Process | ForEach-Object { '{0} {1}' -f $_.ProcessId, $_.ParentProcessId }\"")
        { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        using var ps = Process.Start(psi)!;
        var text = ps.StandardOutput.ReadToEnd();
        ps.WaitForExit();
        var children = new Dictionary<int, List<int>>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(' ');
            if (parts.Length == 2 && int.TryParse(parts[0], out var pid) && int.TryParse(parts[1], out var ppid))
                (children.TryGetValue(ppid, out var l) ? l : children[ppid] = []).Add(pid);
        }
        var result = new HashSet<int>();
        var queue = new Queue<int>([Environment.ProcessId]);
        while (queue.Count > 0)
            foreach (var c in children.GetValueOrDefault(queue.Dequeue()) ?? [])
                if (result.Add(c))
                    queue.Enqueue(c);
        return result;
    }

    private static List<int> AlivePids(IEnumerable<int> pids) =>
        pids.Where(pid => { try { using var p = Process.GetProcessById(pid); return !p.HasExited; } catch (ArgumentException) { return false; } }).ToList();

    /// <summary>Copies the source repo (including .git) to a fresh folder; initialises git when the source has none.</summary>
    private static async Task<TempGitCopy> CopyRepoAsync()
    {
        Assert.True(Directory.Exists(SourceRepo), $"Source repo not found: {SourceRepo}");
        var copy = new TempGitCopy();
        CopyDirectory(SourceRepo, copy.Path);
        if (!Directory.Exists(Path.Combine(copy.Path, ".git")))
        {
            var git = new GitClient();
            await git.RunCheckedAsync(copy.Path, ["init", "-q", "-b", "main"]);
            await git.RunCheckedAsync(copy.Path, ["add", "-A"]);
            await git.RunCheckedAsync(copy.Path,
                ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial"]);
        }
        return copy;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, dir)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(target, Path.GetRelativePath(source, file)), overwrite: true);
    }

    private sealed class TempGitCopy : IDisposable
    {
        private readonly TempDir _dir = new("capataz-realrepo");
        public string Path => _dir.Path;
        public void Dispose() => _dir.Dispose();
    }

    /// <summary>Samples this process plus the real CLIs and keeps the peak total working set.</summary>
    private sealed class MemorySampler : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private long _peak;

        public MemorySampler() => _loop = Task.Run(SampleAsync);
        public long PeakBytes => Interlocked.Read(ref _peak);

        private async Task SampleAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                long total = 0;
                HashSet<int> tree;
                try { tree = DescendantPids(); } catch (Exception) { tree = []; }
                tree.Add(Environment.ProcessId);
                foreach (var pid in tree)
                {
                    try
                    {
                        using var p = Process.GetProcessById(pid);
                        total += p.WorkingSet64;
                    }
                    catch (Exception) { /* exited */ }
                }
                if (total > Interlocked.Read(ref _peak))
                    Interlocked.Exchange(ref _peak, total);
                try { await Task.Delay(500, _cts.Token); } catch (OperationCanceledException) { }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _loop.Wait(TimeSpan.FromSeconds(2));
            _cts.Dispose();
        }
    }
}
