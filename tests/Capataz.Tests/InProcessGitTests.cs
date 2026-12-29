using System.Text.RegularExpressions;
using Capataz.Core.Git;
using Capataz.Core.Processes;
using Capataz.Tests.Support;

namespace Capataz.Tests;

/// <summary>
/// The suite answers most git calls inside the process (<see cref="InProcessGit"/>): this runs the same steps with it and
/// with git.exe on two equal repositories and compares every answer and what git then sees in both.
/// </summary>
public class InProcessGitTests
{
    private static readonly string[] Owner = ["-c", "user.name=João Dono", "-c", "user.email=dono@localhost", "-c", "commit.gpgsign=false"];

    private sealed class Side(TempGitRepo repo, bool inProcess) : IDisposable
    {
        private readonly TempDir _out = new("capataz-twin");
        private readonly Dictionary<string, string> _trees = [];
        public string Repo => repo.Path;
        public string Tree(string name) => Path.Combine(_out.Path, name);

        public async Task<GitResult> GitAsync(string directory, params string[] args)
        {
            args = [.. args.Select(a => a.Replace("{out}", _out.Path))];
            if (!inProcess)
                return await RealAsync(directory, args);
            var answer = InProcessGit.TryRun(directory, args, null);
            Assert.True(answer is not null, "not answered in process: git " + string.Join(' ', args));
            return answer;
        }

        /// <summary>git.exe whatever the side; its own process runner, as GitClient would answer in process.</summary>
        public static async Task<GitResult> RealAsync(string directory, params string[] args)
        {
            var output = new System.Text.StringBuilder();
            var error = new System.Text.StringBuilder();
            var result = await ProcessRunner.RunAsync(
                new ProcessSpec { FileName = ExecutableResolver.Resolve("git")!, Arguments = args, WorkingDirectory = directory },
                line => { (line.Stream == OutputStream.StdOut ? output : error).Append(line.Text).Append('\n'); return ValueTask.CompletedTask; },
                TimeSpan.FromMinutes(1), CancellationToken.None);
            return new GitResult(result.ExitCode, output.ToString(), error.ToString());
        }

        /// <summary>Commits hold the time, so they are compared by tree; folders by name.</summary>
        public async Task<string> NormalizeAsync(string text)
        {
            foreach (var path in new[] { _out.Path, Repo, RealPath.Resolve(_out.Path), RealPath.Resolve(Repo) })
                text = text.Replace(path.Replace('\\', '/'), "<dir>", StringComparison.OrdinalIgnoreCase).Replace(path, "<dir>", StringComparison.OrdinalIgnoreCase);
            var unknown = Regex.Matches(text, "\\b[0-9a-f]{40}\\b").Select(m => m.Value).Distinct().Where(s => !_trees.ContainsKey(s)).ToArray();
            if (unknown.Length > 0)
            {
                var trees = (await RealAsync(Repo, ["rev-parse", .. unknown.Select(s => s + "^{tree}")])).StdOut.Split('\n');
                for (var i = 0; i < unknown.Length; i++)
                    _trees[unknown[i]] = trees[i].Trim();
            }
            foreach (var (sha, tree) in _trees)
                text = text.Replace(sha, "tree:" + tree);
            return Regex.Replace(text, @"(\(was|HEAD is now at) [0-9a-f]{7,}", "$1");
        }

        public void Dispose()
        {
            _out.Dispose();
            repo.Dispose();
        }
    }

    private static async Task CompareAsync(Func<Side, Action<GitResult>, Task> steps)
    {
        var logs = new List<string>[2];
        for (var i = 0; i < 2; i++)
        {
            using var side = new Side(await TempGitRepo.CreateAsync(), inProcess: i == 1);
            var results = new List<GitResult>();
            await steps(side, results.Add);
            var log = logs[i] = [];
            foreach (var r in results)
                log.Add($"exit {r.ExitCode}: {(await side.NormalizeAsync(r.StdOut)).TrimEnd('\n')}"); // the line reader ends every line
            // What git itself makes of the result.
            foreach (var view in new[]
            {
                new[] { "for-each-ref", "--format=%(refname) %(objectname)" }, ["worktree", "list", "--porcelain"], ["status", "--porcelain"],
                ["log", "--all", "--topo-order", "--format=%T %an %ae %P%n%B"], ["fsck", "--no-dangling"],
            })
                log.Add($"{view[0]}: {Sorted(view[0], await side.NormalizeAsync((await Side.RealAsync(side.Repo, view)).StdOut))}");
            foreach (var tree in Directory.EnumerateDirectories(side.Tree("")))
                log.Add($"{Path.GetFileName(tree)}: {(await Side.RealAsync(tree, "status", "--porcelain=v2", "--branch")).StdOut.Split('\n').Count(l => l.Length > 0 && l[0] != '#')} changes; "
                    + string.Join(",", Directory.EnumerateFiles(tree, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(tree, f) + "=" + (Path.GetFileName(f) == ".git" ? "" : File.ReadAllText(f))).Order(StringComparer.Ordinal)));
        }
        var different = logs[0].Zip(logs[1]).Where(p => p.First != p.Second).Select(p => $"--- git\n{p.First}\n--- in process\n{p.Second}").ToList();
        Assert.True(different.Count == 0 && logs[0].Count == logs[1].Count, string.Join("\n\n", different));
    }

    /// <summary>Commits of the same second come in any order.</summary>
    private static string Sorted(string view, string text) =>
        view == "log" ? string.Join('\n', text.Split('\n').Order(StringComparer.Ordinal)) : text;

    [Fact]
    [Trait("Category", "Slow")]
    public Task A_job_with_two_branches_and_their_integration() => CompareAsync(async (s, log) =>
    {
        log(await s.GitAsync(s.Repo, "rev-parse", "--is-inside-work-tree", "--show-toplevel"));
        log(await s.GitAsync(s.Repo, "rev-parse", "--verify", "--quiet", "--end-of-options", "HEAD^{commit}"));
        log(await s.GitAsync(s.Repo, "symbolic-ref", "-q", "HEAD"));
        log(await s.GitAsync(s.Repo, "symbolic-ref", "--quiet", "--short", "HEAD"));
        log(await s.GitAsync(s.Repo, "config", "--get", "branch.main.remote"));
        File.AppendAllText(Path.Combine(s.Repo, ".git", "config"), "[user]\n\tname = João Dono\n\temail = dono@example.com\n");
        var start = (await s.GitAsync(s.Repo, "rev-parse", "HEAD")).StdOut.Trim();
        foreach (var name in new[] { "a", "b" })
        {
            log(await s.GitAsync(s.Repo, "worktree", "add", "-b", "job/" + name, "{out}/" + name, start));
            log(await s.GitAsync(s.Tree(name), "config", "--get", "user.name"));
            Directory.CreateDirectory(Path.Combine(s.Tree(name), "src"));
            File.WriteAllText(Path.Combine(s.Tree(name), "src", name + ".txt"), "one\ntwo\n");
            File.WriteAllText(Path.Combine(s.Tree(name), "README.md"), name == "a" ? "# Test repo\r\nmore\r\n" : "# Test repo\n");
            log(await s.GitAsync(s.Tree(name), "add", "-A"));
            log(await s.GitAsync(s.Tree(name), "diff", "--cached", "--name-only"));
            log(await s.GitAsync(s.Tree(name), [.. Owner, "commit", "--quiet", "-m", $"capataz: {name}\n\n\nTask 1  \n\nCapataz-Task: 1"]));
            var tip = (await s.GitAsync(s.Tree(name), "rev-parse", "HEAD")).StdOut.Trim();
            log(await s.GitAsync(s.Repo, "diff", "--name-status", "-M", start, tip));
            log(await s.GitAsync(s.Repo, "diff", "--name-only", "--no-renames", "-z", start, tip));
            log(await s.GitAsync(s.Repo, "diff", start, tip));
            log(await s.GitAsync(s.Repo, "merge-base", "--is-ancestor", start, tip));
            log(await s.GitAsync(s.Repo, "merge-base", "--is-ancestor", tip, start));
        }
        log(await s.GitAsync(s.Repo, "worktree", "add", "-b", "job/integration", "{out}/i", start));
        foreach (var name in new[] { "a", "b" })
        {
            log(await s.GitAsync(s.Tree("i"), [.. Owner, "merge", "--no-commit", "--no-ff", "--no-stat", "--end-of-options", "job/" + name]) with { StdOut = "" });
            log(await s.GitAsync(s.Tree("i"), "add", "-A"));
            log(await s.GitAsync(s.Tree("i"), [.. Owner, "commit", "--quiet", "--allow-empty", "-m", "Merge " + name]));
        }
        log(await s.GitAsync(s.Repo, "ls-tree", "-r", "--name-only", "job/integration"));
        log(await s.GitAsync(s.Repo, "diff", start, "job/integration"));
    });

    [Fact]
    [Trait("Category", "Slow")]
    public Task Merges_that_fast_forward_and_that_do_not() => CompareAsync(async (s, log) =>
    {
        foreach (var name in new[] { "a", "b" })
        {
            log(await s.GitAsync(s.Repo, "worktree", "add", "-b", name, "{out}/" + name, "HEAD"));
            File.WriteAllText(Path.Combine(s.Tree(name), name + ".txt"), name);
            log(await s.GitAsync(s.Tree(name), "add", "-A"));
            log(await s.GitAsync(s.Tree(name), [.. Owner, "commit", "--quiet", "-m", name]));
        }
        log(await s.GitAsync(s.Repo, "worktree", "add", "-b", "c", "{out}/c", "HEAD"));
        foreach (var name in new[] { "a", "b" })
            log(await s.GitAsync(s.Tree("c"), [.. Owner, "merge", "--no-edit", "--no-stat", "--end-of-options", name]) with { StdOut = "" });
    });

    [Fact]
    [Trait("Category", "Slow")]
    public Task The_internal_refs_of_a_job() => CompareAsync(async (s, log) =>
    {
        const string One = "capataz/job-1/one", Two = "capataz/job-1/two";
        var start = (await s.GitAsync(s.Repo, "rev-parse", "HEAD")).StdOut.Trim();
        log(await s.GitAsync(s.Repo, "rev-parse", "--verify", "--quiet", One));
        log(await s.GitAsync(s.Repo, "update-ref", "refs/" + One, start, ""));
        log(await s.GitAsync(s.Repo, "worktree", "add", "--detach", "{out}/w", start));
        File.WriteAllText(Path.Combine(s.Tree("w"), "one.txt"), "one\n");
        log(await s.GitAsync(s.Tree("w"), "add", "-A"));
        log(await s.GitAsync(s.Tree("w"), [.. Owner, "commit", "--quiet", "-m", "one"]));
        var tip = (await s.GitAsync(s.Tree("w"), "rev-parse", "HEAD")).StdOut.Trim();
        log(await s.GitAsync(s.Tree("w"), "update-ref", "refs/" + One, tip, start));
        log(await s.GitAsync(s.Repo, "rev-parse", "--verify", "--quiet", One));
        log(await s.GitAsync(s.Repo, "update-ref", "refs/" + Two, start));
        log(await s.GitAsync(s.Repo, "branch", "-f", Two, start));
        log(await s.GitAsync(s.Repo, "for-each-ref", "--format=%(objectname) %(refname)", "refs/" + Two, "refs/heads/" + Two, "refs/none"));
        log(await s.GitAsync(s.Repo, "worktree", "add", "--detach", "{out}/m", start));
        File.WriteAllText(Path.Combine(s.Tree("m"), "two.txt"), "two\n");
        log(await s.GitAsync(s.Tree("m"), "add", "-A"));
        log(await s.GitAsync(s.Tree("m"), [.. Owner, "commit", "--quiet", "-m", "two"]));
        log(await s.GitAsync(s.Tree("m"), [.. Owner, "merge", "--no-edit", "--no-stat", "--end-of-options", One]) with { StdOut = "" });
        log(await s.GitAsync(s.Repo, "update-ref", "-d", "refs/" + Two));
    });

    [Fact]
    [Trait("Category", "Slow")]
    public Task A_pooled_worktree_goes_back_and_branches_come_and_go() => CompareAsync(async (s, log) =>
    {
        log(await s.GitAsync(s.Repo, "--version"));
        log(await s.GitAsync(s.Repo, "worktree", "add", "--detach", "{out}/v", "HEAD"));
        log(await s.GitAsync(s.Repo, "worktree", "unlock", "{out}/none"));
        log(await s.GitAsync(s.Repo, "branch", "-f", "there", "HEAD"));
        log(await s.GitAsync(s.Repo, "worktree", "add", "{out}/t", "there"));
        log(await s.GitAsync(s.Tree("t"), "--no-optional-locks", "status", "--porcelain", "--untracked-files=all"));
        File.WriteAllText(Path.Combine(s.Tree("t"), "untracked.txt"), "x");
        log(await s.GitAsync(s.Tree("t"), "status", "--porcelain", "--untracked-files=no"));
        File.WriteAllText(Path.Combine(s.Tree("v"), "new.txt"), "new\n");
        File.Delete(Path.Combine(s.Tree("v"), "README.md"));
        log(await s.GitAsync(s.Tree("v"), "add", "-A"));
        log(await s.GitAsync(s.Tree("v"), [.. Owner, "commit", "--quiet", "-m", "second"]));
        var second = (await s.GitAsync(s.Tree("v"), "rev-parse", "HEAD")).StdOut.Trim();
        log(await s.GitAsync(s.Repo, "branch", "-f", "kept", second));
        log(await s.GitAsync(s.Repo, "branch", "-f", "kept", "HEAD"));
        log(await s.GitAsync(s.Repo, "branch", "-f", "gone", second));
        log(await s.GitAsync(s.Repo, "diff", "--name-status", "-M", "HEAD", "gone"));
        log(await s.GitAsync(s.Repo, "branch", "-D", "gone"));
        log(await s.GitAsync(s.Tree("v"), "checkout", "--force", "--detach", "--quiet", "kept"));
        File.WriteAllText(Path.Combine(s.Tree("v"), "README.md"), "changed");
        log(await s.GitAsync(s.Tree("v"), "checkout", "--force", "--detach", "--quiet", second));
        File.WriteAllText(Path.Combine(s.Tree("v"), "new.txt"), "changed");
        foreach (var path in new[] { "extra/deep/x.txt", "obj/kept.txt", "sub/bin/kept.txt", "sub/gone.txt", "gone.txt" })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(s.Tree("v"), path))!);
            File.WriteAllText(Path.Combine(s.Tree("v"), path), path);
        }
        log(await s.GitAsync(s.Tree("v"), "clean", "-fdxq", "-e", "node_modules", "-e", "obj", "-e", "bin"));
        log(await s.GitAsync(s.Tree("v"), "reset", "--hard", "--quiet", "kept"));
        log(await s.GitAsync(s.Repo, "worktree", "add", "--detach", "{out}/w", "HEAD"));
        TempDir.Delete(s.Tree("w"));
        log(await s.GitAsync(s.Repo, "worktree", "prune"));
    });

    [Fact]
    public async Task What_is_out_of_the_ordinary_goes_to_the_real_git()
    {
        using var repo = await TempGitRepo.CreateAsync();
        GitResult? Try(params string[] args) => InProcessGit.TryRun(repo.Path, args, null);
        Assert.Null(Try("rev-parse", "--verify", "--quiet", "--end-of-options", "nope^{commit}"));
        Assert.Null(Try("-c", "merge.x.driver=y", "rev-parse", "HEAD"));
        Assert.Null(Try("branch", "-D", "main"));
        Assert.Null(Try("push"));
        File.WriteAllText(Path.Combine(repo.Path, "untracked.txt"), "x");
        Assert.Null(Try("--no-optional-locks", "status", "--porcelain"));
        Assert.Null(InProcessGit.TryRun(repo.Path, ["rev-parse", "HEAD"], new Dictionary<string, string> { ["GIT_INDEX_FILE"] = "x" }));
        Assert.Null(InProcessGit.TryRun(Path.GetTempPath(), ["rev-parse", "HEAD"], null));
        Assert.NotNull(Try("rev-parse", "HEAD"));
    }
}
