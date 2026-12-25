using Capataz.Core;
using Capataz.Core.Jobs;

namespace Capataz.Tests;

public sealed class RepoStandardsTests : IDisposable
{
    private readonly string _repo = Directory.CreateTempSubdirectory("capataz-standards-").FullName;
    private readonly RepoStandardsOptions _on = new() { Enabled = true };

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    private void Write(string path, string content)
    {
        var full = Path.Combine(_repo, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }

    private void Skill(string name, string description, string body) =>
        Write($".agents/skills/{name}/SKILL.md", $"---\nname: {name}\ndescription: {description}\n---\n{body}\n");

    [Fact]
    public void The_guide_falls_back_to_claude_md_and_off_reads_nothing()
    {
        Write("CLAUDE.md", "Use tabs.");

        var standards = RepoStandardsLoader.Load(_repo, _on)!;

        Assert.Equal(("Use tabs.", "CLAUDE.md"), (standards.Guide, standards.GuideFile));
        Assert.Null(RepoStandardsLoader.Load(_repo, new RepoStandardsOptions()));
        Write("AGENTS.md", "Use spaces.");
        Assert.Equal("AGENTS.md", RepoStandardsLoader.Load(_repo, _on)!.GuideFile);
    }

    [Fact]
    public void The_catalog_lists_skills_without_bodies_and_a_body_comes_only_when_it_matches()
    {
        Skill("release", "\"Publishing: changelog and version tags\"", "BODY-RELEASE");
        Skill("database", ">\n  Writing migrations\n  for the schema", "BODY-DATABASE");
        Write(".agents/skills/empty/SKILL.md", "---\nname: empty\n---\nNo description.\n");

        var standards = RepoStandardsLoader.Load(_repo, _on)!;
        var catalog = RepoStandardsLoader.Catalog(standards)!;

        Assert.Equal(["database", "release"], standards.Skills.Select(s => s.Name));
        Assert.Contains("- release: Publishing: changelog and version tags (.agents/skills/release/SKILL.md)", catalog);
        Assert.Contains("- database: Writing migrations for the schema", catalog);
        Assert.DoesNotContain("BODY-", catalog);

        var byWords = RepoStandardsLoader.Matching(_repo, standards, "Update the changelog and the version", _on)!;
        Assert.Contains("BODY-RELEASE", byWords);
        Assert.DoesNotContain("BODY-DATABASE", byWords);
        Assert.Contains("BODY-DATABASE", RepoStandardsLoader.Matching(_repo, standards, "Follow the database skill", _on));
        Assert.Null(RepoStandardsLoader.Matching(_repo, standards, "Fix the version label", _on));
    }

    [Fact]
    public void A_skill_matches_without_accents_and_by_acronym()
    {
        Skill("login", "Autenticação da API", "BODY-LOGIN");
        var standards = RepoStandardsLoader.Load(_repo, _on)!;

        Assert.Contains("BODY-LOGIN", RepoStandardsLoader.Matching(_repo, standards, "corrige a autenticacao na api", _on));
        Assert.Null(RepoStandardsLoader.Matching(_repo, standards, "corrige a cor da tela", _on));
    }

    [Fact]
    public void Two_jobs_of_one_repository_share_the_stable_prefix()
    {
        Write("AGENTS.md", "Use tabs.");
        Skill("release", "Publishing the changelog", "BODY-RELEASE");

        LeadRequest Request(string prompt) => new(
            _repo, prompt, ["claude"], null, null,
            ProjectContext: "PROJECT-CONTEXT", RepoMap: "REPO-MAP",
            Standards: RepoStandardsLoader.Catalog(RepoStandardsLoader.Load(_repo, _on)!));

        var prefix = LeadPrompt.StablePrefix(Request("Publish the release"));

        Assert.Equal(prefix, LeadPrompt.StablePrefix(Request("Fix a typo")));
        var map = prefix.IndexOf("REPO-MAP", StringComparison.Ordinal);
        var guide = prefix.IndexOf("Use tabs.", StringComparison.Ordinal);
        Assert.True(map < guide && guide < prefix.IndexOf("PROJECT-CONTEXT", StringComparison.Ordinal));
    }
}
