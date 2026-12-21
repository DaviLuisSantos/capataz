namespace Capataz.Tests;

/// <summary>
/// The Codex plugin lives in its own folder, because the Claude directory refuses another tool's files inside the submitted
/// one; its copy of the skill must stay the same as the Claude plugin's.
/// </summary>
public sealed class PluginSkillSyncTests
{
    [Fact]
    public void CodexSkillMatchesClaudeSkill()
    {
        var plugins = Path.Combine(RepoRoot(), "plugins");
        var claude = Path.Combine(plugins, "capataz", "skills");
        var codex = Path.Combine(plugins, "capataz-codex", "skills");

        var files = Directory.GetFiles(claude, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(claude, f)).Order().ToList();
        Assert.Equal(files, Directory.GetFiles(codex, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(codex, f)).Order().ToList());

        foreach (var file in files)
            Assert.True(
                Normalize(File.ReadAllText(Path.Combine(claude, file))) == Normalize(File.ReadAllText(Path.Combine(codex, file))),
                $"plugins/capataz-codex/skills/{file} differs from plugins/capataz/skills/{file}: copy it over.");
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
