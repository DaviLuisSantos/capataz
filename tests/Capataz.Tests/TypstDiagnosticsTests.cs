using Capataz.Core.Kinds.Engines;

namespace Capataz.Tests;

public class TypstDiagnosticsTests
{
    // Printed by typst 0.15.1 on Windows, with the path of the worktree of the check.
    private const string Root = @"\\?\C:\data\verify\verify-pool\c73029dff5f7\0\";

    private static readonly string Output = $"""
        error: cannot access fields on type string
          ┌─ {Root}theme.typ:2:4
          │
        2 │   x.foo
          │     ^^^

          while calling `caixa` at {Root}parts\a.typ:3:1
            caixa("a")

        warning: no text within stars
          ┌─ {Root}parts\a.typ:2:8
          │
        2 │ = Parte **oi**
          │         ^^
          │
          = hint: using multiple consecutive stars (e.g. **) has no additional effect

        warning: no text within stars
          ┌─ {Root}parts\a.typ:2:12
          │
        2 │ = Parte **oi**
          │             ^^
          │
          = hint: using multiple consecutive stars (e.g. **) has no additional effect

        """;

    [Fact]
    public void Errors_block_and_warnings_warn_with_the_path_of_the_repository_and_the_line()
    {
        var findings = TypstDiagnostics.Parse(Output, ["main.typ", "theme.typ", "a.typ", "parts/a.typ"]);

        Assert.Equal(
        [
            ("blocking", "typst_error", "theme.typ", "theme.typ:2:4: cannot access fields on type string (while calling `caixa` at parts/a.typ:3:1)"),
            ("warning", "typst_warning", "parts/a.typ", "parts/a.typ:2:8: no text within stars (hint: using multiple consecutive stars (e.g. **) has no additional effect) (also at 2:12)"),
        ], findings.Select(f => (f.Severity, f.Rule, f.File, f.Message)));
    }

    [Fact]
    public void An_error_with_no_place_blocks_and_other_output_is_no_finding()
    {
        var error = Assert.Single(TypstDiagnostics.Parse("npm notice\nerror: input file not found (searched at main.typ)\n", []));

        Assert.Equal(("blocking", (string?)null), (error.Severity, error.File));
        Assert.Empty(TypstDiagnostics.Parse("'typst' is not recognized as an internal or external command", []));
    }

    /// <summary>Each check runs in a worktree of its own, and Typst puts its path in this message.</summary>
    [Fact]
    public void A_file_that_was_not_found_is_the_same_error_in_every_worktree_and_another_one_in_another_folder()
    {
        // Printed by typst 0.15.1 on Windows, but for the paths.
        static string Identity(string worktree, string image) => TypstDiagnostics.Identity(Assert.Single(TypstDiagnostics.Parse($"""
            error: file not found (searched at \\?\{worktree}\parts\{image})
              ┌─ \\?\{worktree}\parts\01.typ:2:7
              │
            2 │ #image("logo.png")
              │        ^^^^^^^^^^

              while including `parts/01.typ` at \\?\{worktree}\main.typ:4:1
                include "parts/01.typ"

            """, ["main.typ", "parts/01.typ"])));

        var first = Identity(@"C:\verify (a)\0", @"a\logo (1).png");

        Assert.Contains(@"(searched at parts\a\logo (1).png)", first);
        Assert.DoesNotContain("verify", first);
        Assert.Equal(first, Identity(@"C:\verify (a)\1", @"a\logo (1).png"));
        Assert.NotEqual(first, Identity(@"C:\verify (a)\0", @"b\logo (1).png"));
    }
}
