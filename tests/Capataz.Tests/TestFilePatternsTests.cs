using Capataz.Core.Jobs;

namespace Capataz.Tests;

public sealed class TestFilePatternsTests
{
    [Theory]
    [InlineData("tests/Capataz.Tests/FooTests.cs")]
    [InlineData("src/Foo/BarTest.cs")]
    [InlineData("src/App.Tests/Helper.cs")]
    [InlineData("web/__tests__/a.ts")]
    [InlineData("web/src/a.test.ts")]
    [InlineData("web/src/a.spec.js")]
    [InlineData("pkg/test_utils.py")]
    [InlineData("pkg/utils_test.py")]
    [InlineData("pkg/utils_test.go")]
    [InlineData("spec/models/user_spec.rb")]
    [InlineData("TESTS/a.txt")]
    [InlineData(@"src\Foo\BarTests.cs")]
    public void Defaults_match_test_files(string path) => Assert.True(TestFilePatterns.Matcher(null)(path));

    [Theory]
    [InlineData("src/Capataz.Core/Foo.cs")]
    [InlineData("README.md")]
    [InlineData("src/contest/a.cs")]
    [InlineData("src/latest.txt")]
    public void Defaults_skip_source_files(string path) => Assert.False(TestFilePatterns.Matcher([])(path));

    [Fact]
    public void Custom_patterns_replace_the_defaults()
    {
        var match = TestFilePatterns.Matcher(["checks/*.cs", "a?.txt"]);

        Assert.True(match("checks/One.cs"));
        Assert.False(match("checks/sub/One.cs"));
        Assert.True(match("ab.txt"));
        Assert.False(match("abc.txt"));
        Assert.False(match("tests/FooTests.cs"));
    }
}
