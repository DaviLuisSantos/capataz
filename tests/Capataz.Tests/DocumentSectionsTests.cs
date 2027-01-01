using Capataz.Core.Workspaces;

namespace Capataz.Tests;

/// <summary>Tests for DocumentSections.</summary>
public class DocumentSectionsTests
{
    [Fact]
    public void Split_follows_headings_outside_code_fences_and_limits_blocks()
    {
        var content = "# Guide\nintro\n## Build\n```\n# not a heading\n```\n## Long\n" + new string('x', 4_000);

        var sections = DocumentSections.Split(content);

        Assert.All(sections, s => Assert.Equal("Guide", s.DocumentTitle));
        Assert.Equal(["Guide", "Build", "Long", "Long", "Long"], sections.Select(s => s.Heading));
        Assert.Contains("# not a heading", sections[1].Text);
        Assert.All(sections, s => Assert.True(s.Text.Length <= DocumentSections.MaxBlockChars));
    }

    [Fact]
    public void Select_writes_matching_sections_in_document_order_within_the_limit()
    {
        const string content = "# Guide\n## Deploy\nrelease\n## Colors\nblue\n## Rollback\ndeploy deploy previous release";

        var selected = DocumentSections.Select(content, "how to deploy", repoKey: null, maxChars: 200);

        Assert.Equal("[Guide > Deploy]\nrelease\n\n[Guide > Rollback]\ndeploy deploy previous release", selected);
        Assert.Null(DocumentSections.Select(content, "database migration", repoKey: null, maxChars: 200));
    }

    [Fact]
    public void A_word_of_the_document_title_matches_only_the_section_under_it()
    {
        const string content = "# Guide\nintro\n## Deploy\nrelease\n## Colors\nblue";

        Assert.Equal("[Guide]\nintro", DocumentSections.Select(content, "guide", repoKey: null, maxChars: 200));
    }

    [Fact]
    public void Select_finds_an_accented_word_written_without_the_accent()
    {
        const string content = "# Guia\n## Migração\nbanco\n## Cores\nazul";

        Assert.Equal("[Guia > Migração]\nbanco", DocumentSections.Select(content, "migracao", repoKey: null, maxChars: 200));
    }
}
