using Capataz.Core.Jobs;
using Capataz.Tests.Support;

namespace Capataz.Tests;

public class ReferencedFilesReaderTests
{
    [Fact]
    public async Task Known_paths_with_spaces_are_read()
    {
        using var dir = new TempDir("capataz-reader");
        Directory.CreateDirectory(Path.Combine(dir.Path, "My App"));
        await File.WriteAllTextAsync(Path.Combine(dir.Path, "My App", "Main Form.cs"), "class MainForm { /* body */ }");

        var block = await ReferencedFilesReader.ReadPathsAsync(dir.Path, ["My App/Main Form.cs"]);

        Assert.Contains("### My App/Main Form.cs\nclass MainForm", block);
    }

    [Fact]
    public void ExtractPaths_finds_relative_paths_and_ignores_urls_traversal_and_absolute_paths()
    {
        var prompt = """
            Implemente a Fase 4 de `docs/projects-chat-ux-implementation-plan.md` usando `src/Foo.cs` e `.\src\Bar\Baz.tsx`.
            Veja também https://example.com/docs/ignored.md, http://localhost:5000/api/test.json,
            ../secret.txt, /etc/passwd, e C:\abs.md.
            Repita docs/projects-chat-ux-implementation-plan.md.
            """;

        var paths = ReferencedFilesReader.ExtractPaths(prompt);

        Assert.Equal(
            ["docs/projects-chat-ux-implementation-plan.md", "src/Foo.cs", "src/Bar/Baz.tsx"],
            paths);
    }

    [Fact]
    public async Task ReadAsync_reads_existing_text_files_skips_missing_and_binary_and_truncates()
    {
        using var dir = new TempDir("capataz-ref-files");
        var docsDir = Directory.CreateDirectory(Path.Combine(dir.Path, "docs"));
        await File.WriteAllTextAsync(Path.Combine(docsDir.FullName, "plan.md"), "# Plan\n" + new string('x', 500));
        await File.WriteAllBytesAsync(Path.Combine(docsDir.FullName, "bin.dat"), [1, 2, 0, 3, 4]);
        await File.WriteAllTextAsync(Path.Combine(docsDir.FullName, "second.txt"), "second content");

        var prompt = "Implemente docs/plan.md, docs/missing.md, docs/bin.dat e docs/second.txt";
        var block = await ReferencedFilesReader.ReadAsync(
            dir.Path,
            prompt,
            maxTotalChars: 420,
            maxFileChars: 120);

        Assert.NotNull(block);
        Assert.Contains("## Referenced files (from the request)", block);
        Assert.Contains("### docs/plan.md", block);
        Assert.Contains("[... truncated]", block);
        Assert.DoesNotContain("missing.md", block);
        Assert.DoesNotContain("bin.dat", block);
        Assert.Contains("### docs/second.txt", block);
        Assert.Contains("second content", block);
    }

    // The request cites the file in the user's repository; the lead reads it from a checkout somewhere else.
    [Theory]
    [InlineData(@"{repo}\docs\plan.md", true)]
    [InlineData("{repo}/docs/plan.md", true)]
    [InlineData(@"`{repo}\docs\plan.md`", true)]
    [InlineData(@"{repo}-other\docs\plan.md", false)]
    [InlineData(@"{repo}\..\docs\plan.md", false)]
    public async Task ReadAsync_resolves_absolute_paths_only_inside_the_source_repo(string cited, bool included)
    {
        using var dir = new TempDir("capataz-ref-files");
        var checkout = Directory.CreateDirectory(Path.Combine(dir.Path, "checkout")).FullName;
        Directory.CreateDirectory(Path.Combine(checkout, "docs"));
        await File.WriteAllTextAsync(Path.Combine(checkout, "docs", "plan.md"), "plan body");
        // With a space: the root must be stripped before the prompt is split into tokens.
        var sourceRepo = Path.Combine(dir.Path, "meu repo");

        var prompt = $"analise o plano em {cited.Replace("{repo}", sourceRepo)} e execute";
        var block = await ReferencedFilesReader.ReadAsync(checkout, prompt, sourceRoot: sourceRepo);

        if (included)
            Assert.Contains("### docs/plan.md\nplan body", block);
        else
            Assert.Null(block);
    }

    [Fact]
    public void LeadPrompt_includes_referenced_files_in_job_part_without_changing_stable_prefix()
    {
        var baseReq = new LeadRequest(".", "Implement docs/plan.md", ["dsh"], "dotnet build", null, RepoMap: "docs/plan.md");
        var withFiles = baseReq with { ReferencedFiles = "## Referenced files (from the request)\n\n### docs/plan.md\n# Hello" };

        Assert.Equal(LeadPrompt.StablePrefix(baseReq), LeadPrompt.StablePrefix(withFiles));

        var full = LeadPrompt.Build(withFiles);
        Assert.Contains("### docs/plan.md", full);
        Assert.Contains("# Hello", full);
        Assert.True(full.IndexOf("### docs/plan.md", StringComparison.Ordinal) < full.IndexOf("Job:" + Environment.NewLine, StringComparison.Ordinal));
    }

    [Fact]
    public void LeadPrompt_with_referenced_files_instructs_parallel_wave_splitting_without_changing_stable_prefix()
    {
        var withoutFiles = new LeadRequest(".", "Implement docs/plan.md", ["gemini", "opencode"], "dotnet build", null, RepoMap: "docs/plan.md");
        var withFiles = withoutFiles with { ReferencedFiles = "## Referenced files (from the request)\n\n### docs/plan.md\n# Phase 1" };

        Assert.Equal(LeadPrompt.StablePrefix(withoutFiles), LeadPrompt.StablePrefix(withFiles));

        var prompt = LeadPrompt.JobPart(withFiles);
        Assert.Contains("do NOT bundle everything into one atomic subtask", prompt);
        Assert.DoesNotContain("Use the SMALLEST number of subtasks that makes sense", prompt);
    }
}
