using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public sealed class RepoMapTests
{
    private static async Task<string> CommitAsync(TempGitRepo repo, params string[] files)
    {
        foreach (var f in files)
        {
            var full = Path.Combine(repo.Path, f);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, "x\n");
        }

        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A", "-f"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "more"]);
        return (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
    }

    [Fact]
    public async Task Groups_by_folder_and_skips_ignored_folders_and_binaries()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitAsync(repo, "src/App.cs", "src/Util.cs", "bin/Debug/app.dll", "obj/x.cs",
            "node_modules/pkg/index.js", "dist/out.js", "vendor/lib.go", "assets/logo.png", "docs/guide.md");

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains("src: App.cs, Util.cs", map);
        Assert.Contains("docs: guide.md", map);
        Assert.Contains(".: README.md", map);
        Assert.DoesNotContain("bin", map);
        Assert.DoesNotContain("obj", map);
        Assert.DoesNotContain("node_modules", map);
        Assert.DoesNotContain("dist", map);
        Assert.DoesNotContain("vendor", map);
        Assert.DoesNotContain("logo.png", map);
    }

    [Fact]
    public async Task Cuts_at_max_chars_with_remaining_count()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitAsync(repo, "a/one.cs", "a/two.cs", "b/three.cs", "c/four.cs", "d/five.cs");

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 40, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains("... (+", map);
        Assert.Contains("arquivos)", map);
        Assert.True(map!.Split('\n')[0].Length <= 40);
    }

    private static async Task<string> CommitContentAsync(TempGitRepo repo, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(repo.Path, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content);
        }

        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A", "-f"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "symbols"]);
        return (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
    }

    [Fact]
    public async Task Outlines_public_symbols_per_extension()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("src/Svc.cs", "namespace N;\npublic sealed class Svc {}\npublic interface IThing {}\ninternal record Point(int X);\npublic enum Kind { A }\nclass Hidden {}\n"),
            ("src/Api.cs", "app.MapGet(\"/jobs\", () => 1);\napp.MapPost(\"/jobs/{id}/sync-base\", () => 1);\n"),
            ("web/app.ts", "export interface Job {}\nexport function load() {}\nexport const x = 1;\nfunction hidden() {}\n"),
            ("tools/run.py", "class Runner:\n    pass\ndef main():\n    pass\ndef _private():\n    pass\n"),
            ("cmd/main.go", "package main\nfunc Serve() {}\nfunc helper() {}\ntype Server struct{}\n"),
            ("lib/lib.rs", "pub struct Foo;\npub fn bar() {}\nfn baz() {}\n"));

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains("Public symbols:", map);
        Assert.Contains("src/Svc.cs:\n  public sealed class Svc\n  public interface IThing\n  internal record Point(int X)\n  public enum Kind\n", map);
        Assert.DoesNotContain("Hidden", map);
        Assert.Contains("src/Api.cs:\n  GET /jobs\n  POST /jobs/{id}/sync-base", map);
        Assert.Contains("web/app.ts:\n  export interface Job\n  export function load()\n  export const x = 1", map);
        Assert.DoesNotContain("hidden", map);
        Assert.Contains("tools/run.py:\n  class Runner\n  def main()", map);
        Assert.DoesNotContain("_private", map);
        Assert.Contains("cmd/main.go:\n  func Serve()\n  type Server struct", map);
        Assert.DoesNotContain("helper", map);
        Assert.Contains("lib/lib.rs:\n  pub struct Foo\n  pub fn bar()", map);
        Assert.DoesNotContain("baz", map);
    }

    [Fact]
    public async Task Csharp_public_methods_are_listed_with_their_signature()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("src/Svc.cs", "public sealed class Svc\n{\n    public Svc(int x) {}\n"
                           + "    public async Task<Dictionary<string, int>> LoadAsync(string a, int b)\n    {\n    }\n"
                           + "    public static int Twice(int x) => x * 2;\n    private void Hidden() {}\n    public int Prop { get; set; }\n}\n"));

        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.NotNull(map);
        Assert.Contains(
            "src/Svc.cs:\n  public sealed class Svc\n  public async Task<Dictionary<string, int>> LoadAsync(string a, int b)\n  public static int Twice(int x)", map);
        Assert.DoesNotContain("Hidden", map);
        Assert.DoesNotContain("Prop", map);
        Assert.DoesNotContain("public Svc(int x)", map);
    }

    [Theory]
    [InlineData("    public class Svc { }", "public class Svc")]
    [InlineData("public static int Twice(int x) => x * 2;", "public static int Twice(int x)")]
    [InlineData("export function f({ a, b }: Props) {", "export function f({ a, b }: Props)")]
    [InlineData("def   main(a,\tb):", "def main(a, b)")]
    [InlineData("pub struct Foo;", "pub struct Foo")]
    public void A_signature_is_one_trimmed_line_without_body(string line, string expected) =>
        Assert.Equal(expected, RepoMap.Signature(line));

    [Fact]
    public void A_long_signature_is_capped()
    {
        var line = "public void Run(" + string.Join(", ", Enumerable.Range(0, 40).Select(i => $"int a{i}")) + ")";

        var signature = RepoMap.Signature(line);

        Assert.Equal(160, signature.Length);
        Assert.EndsWith("...", signature);
    }

    [Fact]
    public async Task Without_room_for_signatures_a_file_falls_back_to_its_names()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("src/Svc.cs", "public sealed partial class Svc {}\npublic interface IThing {}\n"));

        var without = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None, symbols: false);
        var compact = "Public symbols:\nsrc/Svc.cs: class Svc, interface IThing";
        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, without!.Length + 1 + compact.Length + 1, CancellationToken.None);

        Assert.NotNull(map);
        Assert.EndsWith(compact, map);
    }

    [Fact]
    public async Task The_map_with_signatures_is_deterministic()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo,
            ("src/A.cs", "public class A { public void Go(int x) {} }\n"),
            ("web/b.ts", "export function b(x: number): string {\n"),
            ("tools/c.py", "def c(x):\n    pass\n"));

        var first = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None, focus: "mexer no A");
        var second = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None, focus: "mexer no A");

        Assert.Equal(first, second);
    }

    [Fact]
    public async Task Symbols_respect_max_chars_and_can_be_turned_off()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo, ("src/Svc.cs", "public class Svc {}\n"));

        var without = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None, symbols: false);
        var tight = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, without!.Length + 5, CancellationToken.None);
        var roomy = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.DoesNotContain("Public symbols", without);
        Assert.DoesNotContain("Public symbols", tight);
        Assert.True(tight!.Length <= without.Length + 5);
        Assert.Contains("src/Svc.cs:\n  public class Svc", roomy);
    }

    [Fact]
    public async Task The_map_of_a_commit_is_built_once()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var commit = await CommitContentAsync(repo, ("src/Svc.cs", "public class Svc {}\n"));

        var first = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);
        File.Delete(Path.Combine(repo.Path, "src", "Svc.cs"));
        var second = await RepoMap.BuildAsync(repo.Git, repo.Path, commit, 10000, CancellationToken.None);

        Assert.Same(first, second);
    }

    [Fact]
    public async Task Returns_null_when_git_fails()
    {
        using var repo = await TempGitRepo.CreateAsync();
        var map = await RepoMap.BuildAsync(repo.Git, repo.Path, "does-not-exist", 1000, CancellationToken.None);
        Assert.Null(map);
    }
}
