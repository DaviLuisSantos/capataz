using Capataz.Core.Verification;

namespace Capataz.Tests;

public class TestImpactTests
{
    [Fact]
    public void Dotnet_test_gets_a_filter_with_the_names_of_the_changed_cs_files()
    {
        var narrowed = TestImpact.Narrow("dotnet test", ["src/Foo.cs", "tests/FooTests.cs", "README.md"]);

        Assert.Equal("dotnet test --filter \"FullyQualifiedName~Foo|FullyQualifiedName~FooTests\"", narrowed);
    }

    [Fact]
    public void Dotnet_test_keeps_its_arguments_and_repeated_names_count_once()
    {
        var narrowed = TestImpact.Narrow("dotnet test Capataz.sln -c Release", ["a/Foo.cs", "b\\Foo.cs"]);

        Assert.Equal("dotnet test Capataz.sln -c Release --filter \"FullyQualifiedName~Foo\"", narrowed);
    }

    [Fact]
    public void The_filter_goes_on_the_test_command_when_the_line_has_more_commands()
    {
        var narrowed = TestImpact.Narrow("dotnet test Capataz.sln && echo done", ["Foo.cs"]);

        Assert.Equal("dotnet test Capataz.sln --filter \"FullyQualifiedName~Foo\" && echo done", narrowed);
    }

    [Fact]
    public void Dotnet_test_with_a_filter_already_or_without_cs_files_runs_complete()
    {
        Assert.Null(TestImpact.Narrow("dotnet test --filter Category=Fast", ["Foo.cs"]));
        Assert.Null(TestImpact.Narrow("dotnet test", ["package.json", "docs/readme.md"]));
        Assert.Null(TestImpact.Narrow("dotnet test", ["Weird Name.cs"]));
    }

    [Fact]
    public void Dotnet_test_more_than_25_unique_names_returns_null()
    {
        var files = Enumerable.Range(1, 26).Select(i => $"src/Class{i}.cs").ToList();
        Assert.Null(TestImpact.Narrow("dotnet test", files));
    }

    [Fact]
    public void Vitest_runs_only_the_related_tests_of_the_ts_and_js_files()
    {
        Assert.Equal(
            "npx vitest related --run src/a.ts src/b.js",
            TestImpact.Narrow("npx vitest run", ["src/a.ts", "src/b.js", "README.md", "src\\a.ts"]));
        Assert.Equal(
            "vitest related --run web/app.tsx",
            TestImpact.Narrow("vitest", ["web/app.tsx"]));
    }

    [Fact]
    public void Vitest_without_ts_or_js_files_or_already_related_runs_complete()
    {
        Assert.Null(TestImpact.Narrow("npx vitest run", ["styles.css"]));
        Assert.Null(TestImpact.Narrow("npx vitest related --run a.ts", ["b.ts"]));
    }

    [Fact]
    public void Pytest_is_narrowed_only_when_testmon_is_detectable()
    {
        Assert.Null(TestImpact.Narrow("pytest", ["app.py"]));
        Assert.Equal(
            "pip install pytest-testmon && pytest --testmon",
            TestImpact.Narrow("pip install pytest-testmon && pytest", ["app.py"]));
        Assert.Null(TestImpact.Narrow("pytest --testmon", ["app.py"]));
    }

    [Theory]
    [InlineData("Passed!  - Failed:     0, Passed:     8, Skipped:     0, Total:     8, Duration: 12 s - Capataz.Tests.dll (net10.0)")]
    [InlineData("Com falha! \u2013 Com falha:     2, Aprovado:     8, Ignorado:     0, Total:    10, Dura\u00e7\u00e3o: 12 s - Capataz.Tests.dll (net10.0)")]
    [InlineData("Total tests: 3")]
    [InlineData("Test summary: total: 12, failed: 0, succeeded: 12, skipped: 0, duration: 1.2s")]
    [InlineData("\u001b[2m      Tests \u001b[22m \u001b[1m\u001b[32m5 passed\u001b[39m\u001b[22m\u001b[90m (5)\u001b[39m")]
    [InlineData("============ 5 passed in 0.12s ============")]
    public void A_summary_that_counts_a_test_shows_that_tests_ran(string line) => Assert.True(TestImpact.ShowsTestsRan(line));

    [Theory]
    [InlineData("")]
    [InlineData("No test matches the given testcase filter `FullyQualifiedName~Foo` in C:\\x\\Foo.Tests.dll")]
    [InlineData("Passed!  - Failed:     0, Passed:     0, Skipped:     0, Total:     0, Duration: 1 ms - Foo.Tests.dll (net10.0)")]
    [InlineData("Total tests: 0")]
    [InlineData("No test files found, exiting with code 0")]
    [InlineData(" Test Files  1 passed (1)")]
    [InlineData("============ no tests ran in 0.01s ============")]
    [InlineData("Build succeeded.")]
    public void Other_lines_do_not_show_that_tests_ran(string line) => Assert.False(TestImpact.ShowsTestsRan(line));

    [Fact]
    public void ShowsTestsRan_IReadOnlyList_returns_true_when_any_line_shows_tests_ran()
    {
        Assert.True(TestImpact.ShowsTestsRan(["Build started...", "Total tests: 5", "Build succeeded."]));
        Assert.False(TestImpact.ShowsTestsRan(["Build started...", "Build succeeded."]));
        Assert.False(TestImpact.ShowsTestsRan([]));
        Assert.False(TestImpact.ShowsTestsRan((IReadOnlyList<string>)null!));
    }

    [Fact]
    public void NarrowToFailedTests_VSTest_extracts_failed_test_names_and_cleans_ansi_and_theory_args()
    {
        var output = new[]
        {
            "\u001b[31mFailed   Namespace.Class.Method1\u001b[0m",
            "Failed Namespace.Class.Method2(int, string)",
            "Passed Namespace.Class.Method3",
            "Some other line"
        };
        var narrowed = TestImpact.NarrowToFailedTests("dotnet test", output);
        Assert.Equal("dotnet test --filter \"FullyQualifiedName~Namespace.Class.Method1|FullyQualifiedName~Namespace.Class.Method2\"", narrowed);
    }

    [Fact]
    public void NarrowToFailedTests_VSTest_returns_null_when_no_failed_tests_or_build_error()
    {
        // Build error
        Assert.Null(TestImpact.NarrowToFailedTests("dotnet test", ["error CS1001: Identifier expected", "Build FAILED."]));
        // All passed
        Assert.Null(TestImpact.NarrowToFailedTests("dotnet test", ["Passed!  - Failed: 0, Passed: 5, Skipped: 0, Total: 5"]));
        // Empty
        Assert.Null(TestImpact.NarrowToFailedTests("dotnet test", []));
        Assert.Null(TestImpact.NarrowToFailedTests("dotnet test", null!));
    }

    [Fact]
    public void NarrowToFailedTests_VSTest_returns_null_when_command_already_has_filter_or_multiple_commands()
    {
        Assert.Null(TestImpact.NarrowToFailedTests("dotnet test --filter Category=Fast", ["Failed Namespace.Class.Method"]));
        Assert.Null(TestImpact.NarrowToFailedTests("dotnet test && dotnet test", ["Failed Namespace.Class.Method"]));
    }

    [Fact]
    public void NarrowToFailedTests_Vitest_extracts_failed_files()
    {
        var output = new[]
        {
            "FAIL  src/components/Button.test.tsx",
            "FAIL  src/utils/helpers.test.ts",
            "PASS  src/other.test.ts"
        };
        var narrowed = TestImpact.NarrowToFailedTests("vitest run", output);
        Assert.Equal("vitest run src/components/Button.test.tsx src/utils/helpers.test.ts", narrowed);
    }

    [Fact]
    public void NarrowToFailedTests_Vitest_returns_null_when_no_failures_or_already_related()
    {
        Assert.Null(TestImpact.NarrowToFailedTests("vitest run", ["PASS  src/a.test.ts"]));
        Assert.Null(TestImpact.NarrowToFailedTests("vitest related --run a.ts", ["FAIL  src/a.test.ts"]));
        Assert.Null(TestImpact.NarrowToFailedTests("vitest run", []));
    }

    [Fact]
    public void NarrowToFailedTests_Pytest_extracts_failed_nodeids()
    {
        var output = new[]
        {
            "FAILED tests/test_foo.py::TestClass::test_method1",
            "FAILED tests/test_bar.py::test_function",
            "PASSED tests/test_baz.py::test_other"
        };
        var narrowed = TestImpact.NarrowToFailedTests("pytest", output);
        Assert.Equal("pytest tests/test_foo.py::TestClass::test_method1 tests/test_bar.py::test_function", narrowed);
    }

    [Fact]
    public void NarrowToFailedTests_Pytest_returns_null_when_no_failures()
    {
        Assert.Null(TestImpact.NarrowToFailedTests("pytest", ["PASSED tests/test_foo.py::test_method"]));
        Assert.Null(TestImpact.NarrowToFailedTests("pytest", []));
    }

    [Fact]
    public void NarrowToFailedTests_unknown_runner_returns_null()
    {
        Assert.Null(TestImpact.NarrowToFailedTests("npm test", ["Failed something"]));
        Assert.Null(TestImpact.NarrowToFailedTests("cargo test", ["FAILED something"]));
    }

    [Theory]
    [InlineData("dotnet test", new[] { "  Failed N.C.A [1 ms]", "\u001b[31m  Failed N.C.B [1 ms]\u001b[0m", "Failed!  - Failed:     2, Passed:     1, Skipped:     0, Total:     3" }, "N.C.A,N.C.B", true)]
    [InlineData("dotnet test", new[] { "  Failed N.C.T(x: 1) [1 ms]", "  Failed N.C.T(x: 2) [1 ms]", "Failed!  - Failed:     2, Passed:     0, Skipped:     0, Total:     2" }, "N.C.T", true)]
    [InlineData("dotnet test", new[] { "  Failed N.C.A [1 ms]", "Com falha! \u2013 Com falha:    10, Aprovado:     8, Ignorado:     0, Total:    18" }, "N.C.A", false)]
    [InlineData("dotnet test", new[] { "  Failed N.C.A [1 ms]" }, "N.C.A", false)]
    [InlineData("dotnet test", new[] { "Foo.cs(3,1): error CS0246: 'Bar' could not be found", "  Failed N.C.A [1 ms]", "Failed!  - Failed:     1, Passed:     1, Skipped:     0, Total:     2" }, "N.C.A", false)]
    [InlineData("pytest", new[] { "FAILED tests/test_a.py::test_x[a - b] - assert 1 == 2", "===== 1 failed, 2 passed in 0.5s =====" }, "tests/test_a.py::test_x[a - b]", true)]
    [InlineData("pytest", new[] { "FAILED tests/test_a.py::test_x - assert 1 == 2", "===== 10 failed, 2 passed in 0.5s =====" }, "tests/test_a.py::test_x", false)]
    [InlineData("vitest run", new[] { "FAIL  src/a.test.ts" }, null, false)]
    public void FailedTestNames_reads_the_names_and_tells_when_some_are_missing(string command, string[] output, string? names, bool complete)
    {
        var failed = TestImpact.FailedTestNames(command, output);

        if (names is null)
        {
            Assert.Null(failed);
            return;
        }
        Assert.NotNull(failed);
        Assert.Equal(names.Split(','), failed.Names);
        Assert.Equal(complete, failed.Complete);
    }

    [Fact]
    public void Other_runners_and_empty_lists_run_complete()
    {
        Assert.Null(TestImpact.Narrow("npm test", ["a.ts"]));
        Assert.Null(TestImpact.Narrow("cargo test", ["a.rs"]));
        Assert.Null(TestImpact.Narrow("dotnet test", []));
        Assert.Null(TestImpact.Narrow("", ["Foo.cs"]));
    }
}
