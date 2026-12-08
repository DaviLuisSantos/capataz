using Capataz.Core.Projects;

namespace Capataz.Tests;

public sealed class FolderBrowserTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("capataz-browse-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Make(string relative)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void List_returns_sorted_subfolders_and_marks_repositories()
    {
        Make("b-plain");
        Make("a-repo/.git");
        File.WriteAllText(Path.Combine(Make("c-worktree"), ".git"), "gitdir: elsewhere");
        Make(".hidden");
        Make("$system");

        var listing = FolderBrowser.List(_root + Path.DirectorySeparatorChar)!;

        Assert.Equal(_root, listing.Path);
        Assert.Equal(Path.GetDirectoryName(_root), listing.Parent);
        Assert.False(listing.IsRepo);
        Assert.Equal(["a-repo", "b-plain", "c-worktree"], listing.Entries.Select(e => e.Name));
        Assert.Equal([true, false, true], listing.Entries.Select(e => e.IsRepo));
    }

    [Fact]
    public void List_without_a_path_returns_the_top_level()
    {
        var listing = FolderBrowser.List(null)!;

        Assert.Null(listing.Path);
        Assert.Null(listing.Parent);
        Assert.NotEmpty(listing.Entries);
    }

    [Theory]
    [InlineData("relative")]
    [InlineData("does-not-exist-capataz")]
    public void List_refuses_relative_paths(string path) => Assert.Null(FolderBrowser.List(path));

    [Fact]
    public void List_returns_null_for_a_missing_folder() =>
        Assert.Null(FolderBrowser.List(Path.Combine(_root, "missing")));

    [Fact]
    public void FindRepositories_looks_next_to_known_projects_and_under_home()
    {
        var known = Make("work/known/.git");
        Make("work/sibling/.git");
        Make("work/notes");
        Make("home/source/repos/at-home/.git");

        var found = FolderBrowser.FindRepositories([Path.GetDirectoryName(known)!], Path.Combine(_root, "home"));

        Assert.Equal(["at-home", "known", "sibling"], found.Select(e => e.Name));
    }
}
