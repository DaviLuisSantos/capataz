using System.Diagnostics;
using System.Globalization;
using System.Text;
using Capataz.Core;
using Capataz.Core.Git;
using Capataz.Core.Processes;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Xunit.Abstractions;

namespace Capataz.Tests;

/// <summary>Runs only with CAPATAZ_BENCH=1: the benchmarks spend real subscription quota.</summary>
public sealed class BenchFactAttribute : FactAttribute
{
    public const string EnvVar = "CAPATAZ_BENCH";

    public BenchFactAttribute()
    {
        if (Environment.GetEnvironmentVariable(EnvVar) != "1")
            Skip = $"Real benchmark; set {EnvVar}=1 to run (uses real CLIs and subscription quota).";
    }
}

/// <summary>
/// Benchmark of issue #40: the Codex worker through `codex exec` against the warm `codex app-server`, and an ACP worker
/// (Antigravity, `agy acp`) with and without the process pool. Each small change task runs once per arm, in a fresh
/// git repository, with the arm order alternating from task to task (A,B then B,A) to cancel machine-load drift.
/// Optional env: CAPATAZ_BENCH_OUT (CSV file, appended), CAPATAZ_BENCH_TASKS (how many tasks, default all),
/// CAPATAZ_CODEX, CAPATAZ_AGY (executables), CAPATAZ_BENCH_CODEX_MODEL, CAPATAZ_BENCH_AGY_MODEL.
/// </summary>
public class WorkerBenchRealTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(6);

    private sealed record BenchTask(string Name, Dictionary<string, string> Files, string Prompt);

    private sealed record Sample(
        string Arm, string Task, double WallSec, double? FirstOutputSec, bool Passed, int ExitCode, bool TimedOut,
        long? InputTokens, long? OutputTokens, string? Error);

    private const string Rule = " Make `python check.py` pass. Do not modify check.py. Keep the change minimal and do not add files.";

    private static readonly BenchTask[] Tasks =
    [
        new("fix-add",
            new()
            {
                ["calc.py"] = "def add(a, b):\n    return a - b\n",
                ["check.py"] = "from calc import add\nassert add(2, 3) == 5\nassert add(-1, 1) == 0\nprint('ok')\n",
            },
            "Fix the bug in calc.py." + Rule),
        new("docstring",
            new()
            {
                ["util.py"] = "def clamp(x, lo, hi):\n    return max(lo, min(x, hi))\n",
                ["check.py"] = "import util\nassert util.clamp.__doc__ and len(util.clamp.__doc__.strip()) > 10\n" +
                               "assert util.clamp(5, 0, 3) == 3 and util.clamp(-1, 0, 3) == 0\nprint('ok')\n",
            },
            "Add a docstring to the clamp function in util.py describing what it returns." + Rule),
        new("rename-local",
            new()
            {
                ["stats.py"] = "def total(items):\n    s = 0\n    for i in items:\n        s += i\n    return s\n",
                ["check.py"] = "import re, stats\nsrc = open('stats.py').read()\nassert 'running_sum' in src\n" +
                               "assert not re.search(r'\\bs\\b', src)\nassert stats.total([1, 2, 3]) == 6\nprint('ok')\n",
            },
            "In stats.py rename the local variable `s` of total() to `running_sum`." + Rule),
        new("off-by-one",
            new()
            {
                ["seq.py"] = "def last(xs):\n    return xs[len(xs)]\n",
                ["check.py"] = "from seq import last\nassert last([1, 2, 3]) == 3\nassert last(['a']) == 'a'\nprint('ok')\n",
            },
            "Fix the bug in seq.py." + Rule),
        new("add-function",
            new()
            {
                ["text.py"] = "def shout(s):\n    return s.upper()\n",
                ["check.py"] = "from text import is_palindrome\nassert is_palindrome('Racecar')\nassert not is_palindrome('abc')\n" +
                               "assert is_palindrome('')\nprint('ok')\n",
            },
            "Add a function is_palindrome(s) to text.py that ignores letter case." + Rule),
        new("fizzbuzz",
            new()
            {
                ["fb.py"] = "def fb(n):\n    if n % 3 == 0:\n        return 'Fizz'\n    if n % 5 == 0:\n        return 'Buzz'\n" +
                            "    if n % 15 == 0:\n        return 'FizzBuzz'\n    return str(n)\n",
                ["check.py"] = "from fb import fb\nassert fb(15) == 'FizzBuzz'\nassert fb(9) == 'Fizz'\nassert fb(10) == 'Buzz'\n" +
                               "assert fb(7) == '7'\nprint('ok')\n",
            },
            "Fix the bug in fb.py." + Rule),
    ];

    [BenchFact]
    public async Task Codex_exec_vs_app_server()
    {
        var exe = Env("CAPATAZ_CODEX") ?? "codex";
        Assert.True(ExecutableResolver.Resolve(exe) is not null, $"'{exe}' not found on PATH.");
        var settings = Env("CAPATAZ_BENCH_CODEX_MODEL") is { } m ? new WorkerSettings { Model = m } : null;

        await using var client = new CodexAppServerClient(exe, TimeSpan.FromMinutes(10));
        var exec = Build.CodexWorker(new CodexWorkerOptions { Executable = exe });
        var appServer = Build.CodexWorker(new CodexWorkerOptions { Executable = exe, UseAppServer = true }, appServer: client);

        await RunArmsAsync("codex-exec", exec, "codex-appserver", appServer, settings);
    }

    [BenchFact]
    public async Task Acp_unpooled_vs_pooled()
    {
        var exe = Env("CAPATAZ_AGY") ?? "agy";
        Assert.True(ExecutableResolver.Resolve(exe) is not null, $"'{exe}' not found on PATH.");
        var model = Env("CAPATAZ_BENCH_AGY_MODEL");

        await using var pool = Build.AcpProcessPool();
        var unpooled = new AcpWorker("agy", new AcpWorkerOptions { Executable = exe, Arguments = ["acp"], Model = model });
        var pooled = new AcpWorker("agy", new AcpWorkerOptions { Executable = exe, Arguments = ["acp"], Model = model, Pooled = true },
            pool: pool);

        await RunArmsAsync("acp-unpooled", unpooled, "acp-pooled", pooled, null);
        output.WriteLine($"pool processes started: {pool.ProcessesStarted}");
    }

    private async Task RunArmsAsync(string nameA, IWorker a, string nameB, IWorker b, WorkerSettings? settings)
    {
        var count = int.TryParse(Env("CAPATAZ_BENCH_TASKS"), out var n) ? Math.Clamp(n, 1, Tasks.Length) : Tasks.Length;
        var samples = new List<Sample>();
        for (var i = 0; i < count; i++)
        {
            var task = Tasks[i];
            var order = i % 2 == 0 ? new[] { (nameA, a), (nameB, b) } : new[] { (nameB, b), (nameA, a) };
            foreach (var (arm, worker) in order)
            {
                var s = await RunOnceAsync(arm, worker, task, settings);
                samples.Add(s);
                output.WriteLine(Format(s));
                Append(s);
            }
        }

        foreach (var arm in new[] { nameA, nameB })
        {
            var xs = samples.Where(s => s.Arm == arm).ToList();
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{arm}: n={xs.Count} passed={xs.Count(s => s.Passed)} mean={xs.Average(s => s.WallSec):F1}s " +
                $"median={Median(xs.Select(s => s.WallSec)):F1}s first-output={Median(xs.Where(s => s.FirstOutputSec is not null).Select(s => s.FirstOutputSec!.Value)):F1}s"));
        }
    }

    private static async Task<Sample> RunOnceAsync(string arm, IWorker worker, BenchTask task, WorkerSettings? settings)
    {
        using var dir = new TempDir("capataz-bench");
        var repo = RealPath.Resolve(dir.Path);
        var git = new GitClient();
        await git.RunCheckedAsync(repo, ["init", "-q", "-b", "main"]);
        await git.RunCheckedAsync(repo, ["config", "core.autocrlf", "false"]);
        foreach (var (file, text) in task.Files)
            await File.WriteAllTextAsync(Path.Combine(repo, file), text);
        await git.RunCheckedAsync(repo, ["add", "-A"]);
        await git.RunCheckedAsync(repo,
            ["-c", "user.name=Bench", "-c", "user.email=bench@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "initial"]);

        var clock = Stopwatch.StartNew();
        double? first = null;
        WorkerResult? result = null;
        string? error = null;
        try
        {
            result = await worker.RunAsync(repo, task.Prompt, Limit, _ =>
            {
                first ??= clock.Elapsed.TotalSeconds;
                return ValueTask.CompletedTask;
            }, CancellationToken.None, settings);
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
        }
        var wall = clock.Elapsed.TotalSeconds;

        var check = await ProcessRunner.RunAsync(
            new ProcessSpec { FileName = ExecutableResolver.Resolve("python") ?? "python", Arguments = ["check.py"], WorkingDirectory = repo },
            _ => ValueTask.CompletedTask, TimeSpan.FromSeconds(30), CancellationToken.None);
        var checkUntouched = await File.ReadAllTextAsync(Path.Combine(repo, "check.py")) == task.Files["check.py"];

        return new Sample(arm, task.Name, wall, first, check.ExitCode == 0 && checkUntouched,
            result?.ExitCode ?? -1, result?.TimedOut ?? false, result?.Tokens?.InputTokens, result?.Tokens?.OutputTokens,
            error ?? (result is { ExitCode: not 0 } ? result.ErrorTail ?? result.FailureReason ?? result.FinalMessage : null));
    }

    private static string Format(Sample s) => string.Create(CultureInfo.InvariantCulture,
        $"{s.Arm,-16} {s.Task,-13} wall={s.WallSec,6:F1}s first={s.FirstOutputSec,5:F1}s pass={s.Passed} exit={s.ExitCode} " +
        $"timeout={s.TimedOut} in={s.InputTokens} out={s.OutputTokens} {Short(s.Error)}");

    private static void Append(Sample s)
    {
        if (Env("CAPATAZ_BENCH_OUT") is not { } path)
            return;
        var line = string.Join(',', s.Arm, s.Task,
            s.WallSec.ToString("F2", CultureInfo.InvariantCulture),
            s.FirstOutputSec?.ToString("F2", CultureInfo.InvariantCulture) ?? "",
            s.Passed, s.ExitCode, s.TimedOut, s.InputTokens, s.OutputTokens,
            '"' + (Short(s.Error) ?? "").Replace('"', '\'') + '"');
        File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
    }

    private static string? Short(string? text) =>
        text is null ? null : (text.Length <= 160 ? text : text[..160]).ReplaceLineEndings(" ");

    private static double Median(IEnumerable<double> values)
    {
        var xs = values.Order().ToArray();
        return xs.Length == 0 ? double.NaN : xs.Length % 2 == 1 ? xs[xs.Length / 2] : (xs[xs.Length / 2 - 1] + xs[xs.Length / 2]) / 2;
    }

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v.Trim() : null;
}
