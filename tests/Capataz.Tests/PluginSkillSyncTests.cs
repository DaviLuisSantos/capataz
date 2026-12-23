namespace Capataz.Tests;

/// <summary>
/// The Codex and Antigravity plugins live in their own folders, because the Claude directory refuses another tool's files
/// inside the submitted one; their copies of the skill must stay the same as the Claude plugin's.
/// </summary>
public sealed class PluginSkillSyncTests
{
    [Theory]
    [InlineData("capataz-codex")]
    [InlineData("capataz-antigravity")]
    public void CopiedSkillMatchesClaudeSkill(string plugin)
    {
        var plugins = Path.Combine(RepoRoot(), "plugins");
        var claude = Path.Combine(plugins, "capataz", "skills");
        var copy = Path.Combine(plugins, plugin, "skills");

        var files = Directory.GetFiles(claude, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(claude, f)).Order().ToList();
        Assert.Equal(files, Directory.GetFiles(copy, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(copy, f)).Order().ToList());

        foreach (var file in files)
            Assert.True(
                Normalize(File.ReadAllText(Path.Combine(claude, file))) == Normalize(File.ReadAllText(Path.Combine(copy, file))),
                $"plugins/{plugin}/skills/{file} differs from plugins/capataz/skills/{file}: copy it over.");
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n");

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Capataz.sln")))
            dir = dir.Parent;
        Assert.True(dir is not null, "Capataz.sln not found above the test directory.");
        return dir!.FullName;
    }
}
