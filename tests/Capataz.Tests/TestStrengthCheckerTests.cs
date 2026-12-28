using Capataz.Core;
using Capataz.Core.Events;
using Capataz.Core.Git;
using Capataz.Core.Jobs;
using Capataz.Core.Verification;
using Capataz.Tests.Support;
using Microsoft.Extensions.Options;

namespace Capataz.Tests;

public class TestStrengthCheckerTests
{
    [Fact]
    public void Breaks_leave_comments_and_strings_alone_and_are_spread_among_the_files()
    {
        const string cs = """"
            // a == b && true
            /* x != y */
            class Calc
            {
                List<int> Items = [];
                string A = "a == b", B = @"c:\ && ""true""", C = $"{(true ? "<=" : "}")} != x";
                string D = """
                    true && false
                    """;
                bool Less(int a, int b) => a < b;
                bool Both(bool a) => a && a;
                bool Yes() => true;
            }
            """";
        const string ts = """
            const url = 'http://x?a==b'; // true
            const re = /a==b&&true/g;
            const el = <a href="true" />;
            const t = `${value} == true`;
            export const same = (a: number) => a === 1;
            """;

        var all = TestStrengthChecker.SelectMutants([("src/Calc.cs", cs), ("src/same.ts", ts)], 10);

        Assert.Equal(
            ["src/Calc.cs <", "src/same.ts ===", "src/Calc.cs &&", "src/Calc.cs true"],
            all.Select(m => $"{m.Path} {m.Original}"));
        Assert.Equal(10, all[0].Line);
        Assert.Equal("<=", all[0].Replacement);

        var two = TestStrengthChecker.SelectMutants([("src/Calc.cs", cs), ("src/same.ts", ts)], 2);
        Assert.Equal(["src/Calc.cs", "src/same.ts"], two.Select(m => m.Path));
    }

    [Fact]
    public async Task A_source_is_written_back_byte_for_byte_with_its_mark_and_accents()
    {
        using var data = new TempDir("capataz-strength");
        var file = Path.Combine(data.Path, "Calc.cs");
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. "// preço → total\nbool Yes() => true;\n"u8];
        await File.WriteAllBytesAsync(file, bytes);

        await TestStrengthChecker.WriteSourceAsync(file, await TestStrengthChecker.ReadSourceAsync(file, default), default);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(file));
    }

    [Fact]
    public void Test_files_pair_with_the_single_code_file_of_their_name()
    {
        string[] tree =
        [
            "src/Foo.cs", "tests/FooTests.cs", "web/bar.tsx", "web/bar.test.ts", "web/baz.ts", "web/baz.spec.tsx",
            "a/Twice.cs", "b/Twice.cs", "tests/TwiceTests.cs", "tests/NoneTests.cs",
        ];
        var isTest = TestFilePatterns.Matcher(null);

        var pairs = TestStrengthChecker.PairSources([.. tree.Where(isTest)], tree, isTest);

        Assert.Equal(
            ["tests/FooTests.cs=src/Foo.cs", "web/bar.test.ts=web/bar.tsx", "web/baz.spec.tsx=web/baz.ts"],
            pairs.Select(p => $"{p.Key}={p.Value}").Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("Escreva testes para o parser", true)]
    [InlineData("Adicione ao serviço os testes unitários que faltam", true)]
    [InlineData("Add unit tests for the tokenizer", true)]
    [InlineData("Implemente o desconto com testes", true)]
    [InlineData("Aumente a cobertura de testes do módulo", true)]
    [InlineData("Rode os testes e corrija o que falhar", false)]
    [InlineData("Renomeie a classe, sem criar testes", false)]
    [InlineData("Do not add tests, just rename the method", false)]
    public void Detects_a_request_for_tests(string prompt, bool expected) =>
        Assert.Equal(expected, TestRequestDetector.IsTestRequest(prompt));

    [Fact]
    [Trait("Category", "Slow")]
    public async Task A_weak_test_is_weak_and_a_strong_one_strong_and_the_checkout_stays_as_it_was()
    {
        using var repo = await TempGitRepo.CreateAsync();
        using var data = new TempDir("capataz-strength");
        var baseCommit = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        Directory.CreateDirectory(Path.Combine(repo.Path, "src"));
        Directory.CreateDirectory(Path.Combine(repo.Path, "tests"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "src", "Calc.cs"), "bool Less(int a, int b) => a < b;\n");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "tests", "CalcTests.cs"), "// tests\n");
        await repo.Git.RunCheckedAsync(repo.Path, ["add", "-A"]);
        await repo.Git.RunCheckedAsync(repo.Path,
            ["-c", "user.name=Test", "-c", "user.email=test@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "tests"]);
        var final = (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim();
        var refs = await repo.Git.RunCheckedAsync(repo.Path, ["for-each-ref"]);

        var worktrees = new WorktreeManager(repo.Git, Build.Reaper());
        var paths = new DataPaths(data.Path);
        var verifier = new JobVerifier(new Verifier(worktrees), worktrees, null!, Options.Create(new CapatazOptions()), paths);
        var checker = new TestStrengthChecker(worktrees, verifier, paths);
        Task<TestStrengthChecked> CheckAsync(string testCommand) => checker.CheckAsync(
            "job-strength1", repo.Path, baseCommit, final, testCommand, TestFilePatterns.Matcher(null),
            new TestStrengthOptions { Enabled = true }, CancellationToken.None);

        // The weak test only asks for the file; the strong one for the comparison in it.
        var weak = await CheckAsync(OperatingSystem.IsWindows() ? @"if not exist src\Calc.cs exit /b 1" : "test -e src/Calc.cs");
        var strong = await CheckAsync(OperatingSystem.IsWindows()
            ? @"findstr /L /C:""a < b"" src\Calc.cs >nul" : "grep -qF 'a < b' src/Calc.cs");

        Assert.Equal(TestStrengthOutcomes.Weak, weak.Outcome);
        Assert.Equal(["src/Calc.cs:1: < -> <="], weak.Survivors);
        Assert.Equal((1, 0), (weak.Tried, weak.Caught));
        Assert.Equal(TestStrengthOutcomes.Strong, strong.Outcome);
        Assert.Equal((1, 1), (strong.Tried, strong.Caught));
        Assert.Equal(final, (await repo.Git.RunCheckedAsync(repo.Path, ["rev-parse", "HEAD"])).Trim());
        Assert.Equal(refs, await repo.Git.RunCheckedAsync(repo.Path, ["for-each-ref"]));
        Assert.Empty(await repo.Git.RunCheckedAsync(repo.Path, ["status", "--porcelain"]));
        Assert.False(Directory.Exists(paths.VerifyWorktree("strength-trength1")));
    }
}
