using Capataz.Core.Git;

namespace Capataz.Tests;

/// <summary>A git older than 2.24 does not know --end-of-options: say so instead of failing every merge.</summary>
public class GitVersionCheckTests
{
    [Theory]
    [InlineData("git version 2.17.1.windows.2", 2, 17)]
    [InlineData("git version 2.56.1.windows.2", 2, 56)]
    [InlineData("git version 2.43.0", 2, 43)]
    [InlineData("git version 2.39.3 (Apple Git-146)", 2, 39)]
    public void Reads_major_and_minor(string output, int major, int minor) =>
        Assert.Equal(new Version(major, minor), GitVersionCheck.Parse(output));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("not git")]
    public void Unreadable_output_has_no_version(string? output) => Assert.Null(GitVersionCheck.Parse(output));

    [Theory]
    [InlineData("git version 2.17.1.windows.2")]
    [InlineData("git version 2.23.0")]
    public void An_old_git_is_a_problem(string output)
    {
        var problem = GitVersionCheck.Problem(output);
        Assert.NotNull(problem);
        Assert.Contains("2.24", problem);
    }

    [Theory]
    [InlineData("git version 2.24.0")]
    [InlineData("git version 2.56.1.windows.2")]
    [InlineData("git version 3.0.0")]
    [InlineData("garbage")]
    public void A_new_or_unreadable_git_is_not_flagged(string output) => Assert.Null(GitVersionCheck.Problem(output));

    [Fact]
    public async Task The_git_on_this_machine_is_recent_enough() =>
        Assert.Null(await GitVersionCheck.CheckAsync(new GitClient()));
}
