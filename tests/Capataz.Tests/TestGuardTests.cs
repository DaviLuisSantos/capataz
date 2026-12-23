using Capataz.Core.Verification;

namespace Capataz.Tests;

public class TestGuardTests
{
    private static bool IsTest(string path) =>
        path.Contains("Tests/", StringComparison.Ordinal) || path.Contains("test", StringComparison.OrdinalIgnoreCase);

    private static string ModifyDiff(string path, params string[] hunkLines) =>
        $"diff --git a/{path} b/{path}\nindex 111..222 100644\n--- a/{path}\n+++ b/{path}\n@@ -1,5 +1,5 @@\n" +
        string.Join("\n", hunkLines) + "\n";

    private static TestGuardReport Modified(string path, params string[] hunkLines) =>
        TestGuard.Analyze($"M\t{path}\n", ModifyDiff(path, hunkLines), IsTest);

    [Theory]
    [InlineData("Tests/A.cs", "+    [Fact(Skip = \"flaky\")]")]
    [InlineData("Tests/A.cs", "+    [Theory(Skip=\"flaky\")]")]
    [InlineData("Tests/A.cs", "+    [Ignore(\"later\")]")]
    [InlineData("Tests/A.cs", "+    [Skip]")]
    [InlineData("Tests/A.cs", "+        Assert.Skip(\"nope\");")]
    [InlineData("tests/a.test.js", "+  it.skip('works', () => {});")]
    [InlineData("tests/a.test.js", "+describe.skip('suite', () => {});")]
    [InlineData("tests/a.test.js", "+test.skip('works', () => {});")]
    [InlineData("tests/a.test.js", "+xit('works', () => {});")]
    [InlineData("tests/a.test.js", "+xdescribe('suite', () => {});")]
    [InlineData("tests/test_a.py", "+@pytest.mark.skip(reason='x')")]
    [InlineData("tests/test_a.py", "+@pytest.mark.skipif(sys.platform == 'win32', reason='x')")]
    [InlineData("tests/test_a.py", "+@pytest.mark.xfail")]
    [InlineData("tests/test_a.py", "+    pytest.skip('x')")]
    [InlineData("tests/ATest.java", "+    @Disabled")]
    [InlineData("tests/a_test.go", "+\tt.Skip(\"nope\")")]
    public void A_skip_added_to_a_test_is_a_finding(string path, string addedLine)
    {
        var report = Modified(path, " context", addedLine, " context");

        var finding = Assert.Single(report.Findings);
        Assert.Equal(path, finding.File);
        Assert.Equal("skip-added", finding.Kind);
        Assert.Equal(addedLine[1..].Trim(), finding.Line);
        Assert.True(report.Tampered);
        Assert.StartsWith("test tamper:", TestGuard.Describe(report), StringComparison.Ordinal);
    }

    [Fact]
    public void A_skip_in_a_file_that_is_not_a_test_is_ignored()
    {
        var report = TestGuard.Analyze("M\tsrc/App.cs\n", ModifyDiff("src/App.cs", "+    [Ignore]"), IsTest);

        Assert.False(report.Tampered);
        Assert.Empty(report.ModifiedTests);
    }

    [Fact]
    public void A_skip_on_a_removed_line_is_not_a_finding()
    {
        var report = Modified("Tests/A.cs", "-    [Fact(Skip = \"flaky\")]", "+    [Fact]");

        Assert.False(report.Tampered);
    }

    [Fact]
    public void A_removed_assert_without_an_equivalent_is_a_finding()
    {
        var report = Modified("Tests/A.cs", " context", "-        Assert.Equal(3, result);", " context");

        var finding = Assert.Single(report.Findings);
        Assert.Equal("assert-removed", finding.Kind);
        Assert.Equal("Assert.Equal(3, result);", finding.Line);
    }

    [Theory]
    [InlineData("tests/a.test.js", "-  expect(x).toBe(1);")]
    [InlineData("tests/test_a.py", "-    assert x == 1")]
    [InlineData("tests/ATest.java", "-    assertEquals(1, x);")]
    [InlineData("Tests/A.cs", "-        result.Should().Be(1);")]
    [InlineData("tests/spec.js", "-  x.should.equal(1)")]
    public void A_removed_assert_is_found_in_each_language(string path, string removed)
    {
        var report = Modified(path, removed);

        Assert.Equal("assert-removed", Assert.Single(report.Findings).Kind);
    }

    [Fact]
    public void An_assert_that_only_moved_inside_the_hunk_is_not_a_finding()
    {
        var report = Modified(
            "Tests/A.cs",
            "-        Assert.Equal(3, result);",
            " var other = 1;",
            "+        Assert.Equal(3, result);");

        Assert.False(report.Tampered);
    }

    [Fact]
    public void An_assert_rewritten_into_another_assert_is_not_a_finding()
    {
        var report = Modified("Tests/A.cs", "-        Assert.Equal(3, result);", "+        Assert.Equal(4, result);");

        Assert.False(report.Tampered);
    }

    [Fact]
    public void Two_removed_asserts_with_one_replacement_leave_a_finding()
    {
        var report = Modified(
            "Tests/A.cs",
            "-        Assert.Equal(1, a);",
            "-        Assert.Equal(2, b);",
            "+        Assert.Equal(1, a);");

        var finding = Assert.Single(report.Findings);
        Assert.Equal("Assert.Equal(2, b);", finding.Line);
    }

    [Fact]
    public void A_new_test_with_a_skip_is_a_finding()
    {
        var diff =
            "diff --git a/Tests/New.cs b/Tests/New.cs\nnew file mode 100644\nindex 000..111\n--- /dev/null\n+++ b/Tests/New.cs\n@@ -0,0 +1,3 @@\n" +
            "+public class New {\n+    [Fact(Skip = \"x\")]\n+    public void T() { Assert.True(true); }\n";

        var report = TestGuard.Analyze("A\tTests/New.cs\n", diff, IsTest);

        Assert.Equal<string>(["Tests/New.cs"], report.AddedTests);
        Assert.Equal("skip-added", Assert.Single(report.Findings).Kind);
        Assert.False(report.TouchesExistingTests);
        Assert.Null(report.Overlay("base"));
    }

    [Fact]
    public void A_modified_test_without_findings_is_only_listed_as_modified()
    {
        var report = Modified("Tests/A.cs", "-        var x = 1;", "+        var x = 2;");

        Assert.False(report.Tampered);
        Assert.Equal<string>(["Tests/A.cs"], report.ModifiedTests);
        Assert.True(report.TouchesExistingTests);
        var overlay = report.Overlay("abc123");
        Assert.NotNull(overlay);
        Assert.Equal("abc123", overlay!.BaseCommit);
        Assert.Equal<string>(["Tests/A.cs"], overlay.RestorePaths);
    }

    [Fact]
    public void A_deleted_test_is_listed_and_its_removed_asserts_are_not_findings()
    {
        var diff =
            "diff --git a/Tests/Old.cs b/Tests/Old.cs\ndeleted file mode 100644\nindex 111..000\n--- a/Tests/Old.cs\n+++ /dev/null\n@@ -1,2 +0,0 @@\n" +
            "-    Assert.True(true);\n-}\n";

        var report = TestGuard.Analyze("D\tTests/Old.cs\n", diff, IsTest);

        Assert.Equal<string>(["Tests/Old.cs"], report.DeletedTests);
        Assert.False(report.Tampered);
        Assert.Equal<string>(["Tests/Old.cs"], report.Overlay("b")!.RestorePaths);
    }

    [Fact]
    public void A_renamed_existing_test_counts_as_modified_under_its_old_path()
    {
        var diff =
            "diff --git a/Tests/Old.cs b/Tests/Renamed.cs\nsimilarity index 90%\nrename from Tests/Old.cs\nrename to Tests/Renamed.cs\nindex 111..222 100644\n--- a/Tests/Old.cs\n+++ b/Tests/Renamed.cs\n@@ -1,2 +1,2 @@\n" +
            "-class Old {}\n+class Renamed {}\n";

        var report = TestGuard.Analyze("R090\tTests/Old.cs\tTests/Renamed.cs\n", diff, IsTest);

        Assert.Equal<string>(["Tests/Old.cs"], report.ModifiedTests);
        Assert.Empty(report.AddedTests);
        Assert.False(report.Tampered);
    }

    [Fact]
    public void A_skip_added_in_a_renamed_test_is_found_under_the_new_path()
    {
        var diff =
            "diff --git a/Tests/Old.cs b/Tests/Renamed.cs\nsimilarity index 90%\nrename from Tests/Old.cs\nrename to Tests/Renamed.cs\n--- a/Tests/Old.cs\n+++ b/Tests/Renamed.cs\n@@ -1,2 +1,2 @@\n" +
            "+[Ignore]\n";

        var report = TestGuard.Analyze("R090\tTests/Old.cs\tTests/Renamed.cs\n", diff, IsTest);

        Assert.Equal("Tests/Renamed.cs", Assert.Single(report.Findings).File);
    }

    [Fact]
    public void Only_the_tests_the_caller_named_may_lose_an_assertion_and_none_may_be_skipped()
    {
        static string Changed(string file, string line) => $"diff --git a/{file} b/{file}\n--- a/{file}\n+++ b/{file}\n@@ -1,2 +1,2 @@\n{line}\n";
        const string lostAssert = "-    Assert.Equal(1, a);";
        const string status = "M\tTests/A.cs\nM\tTests/B.cs\nD\tTests/C.cs\n";

        var report = TestGuard.Analyze(
            status, Changed("Tests/A.cs", lostAssert) + Changed("Tests/B.cs", lostAssert), IsTest, mayChange: ["Tests/A.cs", "Tests/C.cs"]);
        var skipped = TestGuard.Analyze(status, Changed("Tests/A.cs", "+[Ignore]"), IsTest, mayChange: ["Tests/A.cs"]);

        Assert.Equal<string>(["Tests/A.cs", "Tests/C.cs"], report.DeclaredTests);
        Assert.Equal<string>(["Tests/B.cs"], report.Overlay("b")!.RestorePaths);
        Assert.Equal("Tests/B.cs", Assert.Single(report.Findings).File);
        Assert.Equal("skip-added", Assert.Single(skipped.Findings).Kind);
    }

    [Fact]
    public void Findings_are_scoped_to_each_file_and_hunk()
    {
        var diff =
            "diff --git a/Tests/A.cs b/Tests/A.cs\n--- a/Tests/A.cs\n+++ b/Tests/A.cs\n@@ -1,2 +1,2 @@\n-    Assert.Equal(1, a);\n" +
            "@@ -10,2 +10,2 @@\n+    Assert.Equal(1, a);\n" +
            "diff --git a/src/B.cs b/src/B.cs\n--- a/src/B.cs\n+++ b/src/B.cs\n@@ -1,1 +1,1 @@\n-    Assert.Equal(1, a);\n";

        var report = TestGuard.Analyze("M\tTests/A.cs\nM\tsrc/B.cs\n", diff, IsTest);

        // The assert was removed in one hunk and added in another: not equivalent within a hunk.
        var finding = Assert.Single(report.Findings);
        Assert.Equal("Tests/A.cs", finding.File);
        Assert.Equal("assert-removed", finding.Kind);
    }

    [Fact]
    public void Describe_lists_every_finding()
    {
        var report = new TestGuardReport(
            [], [], [],
            [new TestTamperFinding("Tests/A.cs", "skip-added", "[Ignore]"), new TestTamperFinding("Tests/B.cs", "assert-removed", "Assert.True(x);")]);

        var text = TestGuard.Describe(report);

        Assert.StartsWith("test tamper:", text, StringComparison.Ordinal);
        Assert.Contains("Tests/A.cs", text);
        Assert.Contains("[Ignore]", text);
        Assert.Contains("Tests/B.cs", text);
        Assert.Contains("Assert.True(x);", text);
    }

    [Theory]
    [InlineData(@"C:\verify\job-1\tests\ATests.cs(12,5): error CS7036: missing argument [C:\verify\job-1\tests\A.csproj]")]
    [InlineData("tests/a.test.ts(3,5): error TS2554: Expected 2 arguments, but got 1.")]
    [InlineData("tests/a.test.ts:3:5 - error TS2345: Argument of type 'string' is not assignable.")]
    [InlineData("error[E0061]: this function takes 2 arguments\n  --> tests/a.rs:4:9\nerror: could not compile `a`")]
    public void Restored_tests_that_no_longer_compile_are_a_mismatch(string output)
    {
        string[] tail = [.. output.Split('\n'), "Build FAILED.", "    1 Error(s)"];

        Assert.True(TestGuard.IsOverlayCompileMismatch(tail, ["tests/ATests.cs", "tests/a.test.ts", "tests/a.rs"]));
    }

    [Theory]
    [InlineData("src/App.cs(3,1): error CS7036: missing argument")]
    [InlineData("tests/ATests.cs(3,1): error CS0246: type not found")]
    [InlineData("The log mentions CS7036 and nothing else")]
    [InlineData("  Assert.Equal() Failure: Values differ")]
    public void Anything_else_is_not_a_mismatch(string line)
    {
        const string mismatch = "tests/ATests.cs(1,1): error CS1501: no overload";

        Assert.False(TestGuard.IsOverlayCompileMismatch([line], ["tests/ATests.cs"]));
        if (!line.StartsWith("The log", StringComparison.Ordinal))
            Assert.False(TestGuard.IsOverlayCompileMismatch([mismatch, line], ["tests/ATests.cs"]));
    }

    [Fact]
    public void Empty_input_gives_an_empty_report()
    {
        var report = TestGuard.Analyze("", "", IsTest);

        Assert.False(report.Tampered);
        Assert.False(report.TouchesExistingTests);
        Assert.Empty(report.AddedTests);
    }
}
