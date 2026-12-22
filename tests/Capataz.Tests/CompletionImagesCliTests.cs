using Capataz.Core.Completions;

namespace Capataz.Tests;

public class CompletionImagesCliTests
{
    private static readonly string Folder = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "capataz-images");

    private static readonly CompletionImage[] Images =
    [
        new(Path.Combine(Folder, "a.png"), "image/png"),
        new(Path.Combine(Folder, "b.png"), "image/png"),
    ];

    [Fact]
    public void Claude_gets_the_folder_and_the_read_tool() =>
        Assert.Equal(
            ["-p", "--output-format", "json", "--json-schema", "{}", "--tools", "Read", "--add-dir", Folder, "--safe-mode", "--no-session-persistence"],
            ClaudeCompletion.Arguments("{}", null, Images));

    [Fact]
    public void Claude_without_images_keeps_no_tools() =>
        Assert.Equal(
            ["-p", "--output-format", "json", "--json-schema", "{}", "--tools", "", "--safe-mode", "--no-session-persistence"],
            ClaudeCompletion.Arguments("{}", null, []));

    [Fact]
    public void Codex_gets_one_image_argument_each_before_the_options() =>
        Assert.Equal(
            ["exec", "-i", Images[0].Path, "-i", Images[1].Path, "--json", "-s", "read-only", "--skip-git-repo-check", "--ephemeral", "--output-schema", "s.json", "-o", "o.json", "-C", "repo", "-"],
            CodexCompletion.Arguments("s.json", "o.json", "repo", null, Images));

    [Fact]
    public void Codex_without_images_keeps_its_arguments() =>
        Assert.Equal(
            ["exec", "--json", "-s", "read-only", "--skip-git-repo-check", "--ephemeral", "--output-schema", "s.json", "-o", "o.json", "-C", "repo", "-"],
            CodexCompletion.Arguments("s.json", "o.json", "repo", null, []));
}
