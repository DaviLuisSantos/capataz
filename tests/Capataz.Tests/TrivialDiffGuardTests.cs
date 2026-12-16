using Capataz.Core.Jobs;

namespace Capataz.Tests;

public class TrivialDiffGuardTests
{
    [Fact]
    public void Html_comment_with_bom_is_trivial()
    {
        const string diff =
            "diff --git a/docs/plan.md b/docs/plan.md\n" +
            "index 111..222 100644\n" +
            "--- a/docs/plan.md\n" +
            "+++ b/docs/plan.md\n" +
            "@@ -1,2 +1,3 @@\n" +
            "+\uFEFF<!-- Phase 2 Plan Reviewed -->\n" +
            " # Plano";

        Assert.True(TrivialDiffGuard.IsTrivialCommentOnlyDiff(diff));
    }

    [Fact]
    public void Whitespace_only_diff_is_trivial()
    {
        const string diff =
            "diff --git a/a.md b/a.md\n" +
            "--- a/a.md\n" +
            "+++ b/a.md\n" +
            "@@ -1 +1,2 @@\n" +
            " line\n" +
            "+   \n";

        Assert.True(TrivialDiffGuard.IsTrivialCommentOnlyDiff(diff));
    }

    [Fact]
    public void Real_markdown_text_and_code_diffs_are_not_trivial()
    {
        const string mdDiff =
            "diff --git a/docs/plan.md b/docs/plan.md\n" +
            "--- a/docs/plan.md\n" +
            "+++ b/docs/plan.md\n" +
            "@@ -1 +1,2 @@\n" +
            " # Plano\n" +
            "+## Nova seção\n";

        const string csDiff =
            "diff --git a/src/A.cs b/src/A.cs\n" +
            "--- a/src/A.cs\n" +
            "+++ b/src/A.cs\n" +
            "@@ -1 +1,2 @@\n" +
            " // header\n" +
            "+var x = 1;\n";

        Assert.False(TrivialDiffGuard.IsTrivialCommentOnlyDiff(mdDiff));
        Assert.False(TrivialDiffGuard.IsTrivialCommentOnlyDiff(csDiff));
        Assert.False(TrivialDiffGuard.IsTrivialCommentOnlyDiff(""));
    }
}
