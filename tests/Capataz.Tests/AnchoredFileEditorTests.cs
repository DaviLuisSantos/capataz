using Capataz.Core.Workers;

namespace Capataz.Tests;

public sealed class AnchoredFileEditorTests
{
    private const string Content = "class A\r\n{\r\n    int x = 1;\r\n}\r\n";

    private static (int Line, string Hash) AnchorOf(string content, int line) =>
        AnchoredFileEditor.ParseAnchor(AnchoredFileEditor.FormatWithAnchors(content).Split('\n')[line - 1].Split('|')[0])!.Value;

    [Fact]
    public void ApplyAnchoredEdit_replaces_range_when_hashes_match()
    {
        var (line, hash) = AnchorOf(Content, 3);

        // With the anchors copied, as models do, and with the line breaks of the model.
        var (ok, updated) = AnchoredFileEditor.ApplyAnchoredEdit(Content, line, hash, line, hash, $"3:{hash}|     int x = 2;\n4:00|     int y = 3;");

        Assert.True(ok, updated);
        Assert.Equal("class A\r\n{\r\n    int x = 2;\r\n    int y = 3;\r\n}\r\n", updated);
    }

    [Theory]
    [InlineData("a\nb\r\nc\nd", "X", "a\nX\nc\nd")] // the breaks of the other lines stay
    [InlineData("a\nb\nc", "", "a\nc")]
    public void An_edit_touches_only_its_lines(string content, string replacement, string expected)
    {
        var (line, hash) = AnchorOf(content, 2);

        Assert.Equal((true, expected), AnchoredFileEditor.ApplyAnchoredEdit(content, line, hash, line, hash, replacement));
    }

    [Fact]
    public void ApplyAnchoredEdit_rejects_stale_hash_with_current_context()
    {
        var (line, hash) = AnchorOf(Content, 3);
        var changed = Content.Replace("x = 1", "x = 9");

        var (ok, error) = AnchoredFileEditor.ApplyAnchoredEdit(changed, line, hash, line, hash, "    int x = 2;");

        Assert.False(ok);
        Assert.Contains($"3:{AnchorOf(changed, 3).Hash}|     int x = 9;", error);
    }

    [Theory]
    [InlineData("42:a3", true)]
    [InlineData(" 42:a3 ", true)]
    [InlineData("42:a3|", true)]
    [InlineData("42:a3| int x = 1;", true)]
    [InlineData("42:a3| a ? b : c", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("42", false)]
    [InlineData("42| int x = 1;", false)]
    [InlineData("42:abc", false)]
    [InlineData("x:a3", false)]
    public void ParseAnchor_reads_an_anchor_with_or_without_the_code_after_it(string? anchor, bool isAnchor)
    {
        var expected = isAnchor ? ((int, string)?)(42, "a3") : null;

        Assert.Equal(expected, AnchoredFileEditor.ParseAnchor(anchor));
    }
}
