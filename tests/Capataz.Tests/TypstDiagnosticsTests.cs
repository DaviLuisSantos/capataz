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
}
