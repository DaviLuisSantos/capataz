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
    public void Other_runners_and_empty_lists_run_complete()
    {
        Assert.Null(TestImpact.Narrow("npm test", ["a.ts"]));
        Assert.Null(TestImpact.Narrow("cargo test", ["a.rs"]));
        Assert.Null(TestImpact.Narrow("dotnet test", []));
        Assert.Null(TestImpact.Narrow("", ["Foo.cs"]));
    }
}
