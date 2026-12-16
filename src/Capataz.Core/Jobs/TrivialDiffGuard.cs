namespace Capataz.Core.Jobs;

/// <summary>
/// Detects trivial diffs consisting solely of whitespace, UTF-8 BOMs, or HTML placeholder comments
/// (such as <c>&lt;!-- Phase 2 Plan Reviewed --&gt;</c>) so a <c>no_changes</c> repair cannot pass with a no-op edit.
/// </summary>
public static class TrivialDiffGuard
{
    public static bool IsTrivialCommentOnlyDiff(string? unifiedDiff)
    {
        if (string.IsNullOrWhiteSpace(unifiedDiff))
            return false;

        var sawChangedLine = false;
        var inHtmlComment = false;
        char? activeSign = null;

        foreach (var rawLine in unifiedDiff.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var isHeader = line.StartsWith("+++", StringComparison.Ordinal)
                || line.StartsWith("---", StringComparison.Ordinal);

            if (isHeader || line.Length == 0 || (line[0] != '+' && line[0] != '-'))
            {
                // Ignore git's "\ No newline at end of file" marker unless an HTML comment was left open.
                if (inHtmlComment)
                    return false;
                activeSign = null;
                continue;
            }

            var sign = line[0];
            if (inHtmlComment && activeSign != sign)
                return false;

            sawChangedLine = true;
            activeSign = sign;
            var body = line[1..].Trim('\uFEFF', ' ', '\t');

            if (!ConsumeTrivialBody(body, ref inHtmlComment))
                return false;
        }

        return sawChangedLine && !inHtmlComment;
    }

    private static bool ConsumeTrivialBody(string body, ref bool inHtmlComment)
    {
        var i = 0;
        while (i < body.Length)
        {
            if (inHtmlComment)
            {
                var closeIdx = body.IndexOf("-->", i, StringComparison.Ordinal);
                if (closeIdx < 0)
                    return true;
                inHtmlComment = false;
                i = closeIdx + 3;
                continue;
            }

            while (i < body.Length && (char.IsWhiteSpace(body[i]) || body[i] == '\uFEFF'))
                i++;

            if (i >= body.Length)
                return true;

            if (body.AsSpan(i).StartsWith("<!--", StringComparison.Ordinal))
            {
                inHtmlComment = true;
                i += 4;
                continue;
            }

            return false;
        }

        return true;
    }
}
