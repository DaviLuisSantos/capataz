using System.Text.RegularExpressions;
using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

/// <summary>
/// The free parts of a local Git request, the commit message and the names of files, read from the text as it was typed:
/// folding accents or spaces would change them. What is left is the order itself.
/// </summary>
internal static partial class LocalGitDetails
{
    private const string Push = @"(?:e|and)\s+(?:(?:d[áa]|de|dar|fa[çc]a|faz)\s+)?(?:o\s+|um\s+)?push";

    /// <summary>Splits at the first "com a mensagem", "with the message" or "-m". False when there is none.</summary>
    public static bool TryMessage(string prompt, out string order, out string rest)
    {
        var intro = MessageIntro().Match(prompt);
        order = intro.Success ? prompt[..intro.Index] : prompt;
        rest = intro.Success ? prompt[(intro.Index + intro.Length)..].Trim() : "";
        return intro.Success;
    }

    /// <summary>
    /// The message in <paramref name="rest"/> and what follows it. Quotes say where it ends; without them it is the whole
    /// rest. <paramref name="quoted"/> tells which; null when the quotes do not close or hold nothing.
    /// </summary>
    public static (string Message, string After)? Message(string rest, out bool quoted)
    {
        quoted = rest.Length > 0 && Closing(rest[0]) is not null;
        if (!quoted)
            return rest.Length == 0 ? null : (rest, "");
        var end = rest.IndexOf(Closing(rest[0])!.Value, 1);
        if (end < 0 || rest[1..end].Trim() is not { Length: > 0 } message)
            return null;
        return (message, rest[(end + 1)..]);
    }

    /// <summary>Splits "commit do arquivo a.txt e b.txt e push" into the order and the names. False when no file is named.</summary>
    public static bool TryFiles(string order, out string command, out string[] files, out string after)
    {
        (command, files, after) = (order, [], "");
        var intro = FilesIntro().Match(order);
        if (!intro.Success)
            return false;
        var list = order[(intro.Index + intro.Length)..].Trim();
        var end = FilesEnd().Match(list);
        if (end.Success)
            (list, after) = (list[..end.Index], end.Value);

        var names = new List<string>();
        var at = 0;
        while (at < list.Length)
        {
            var name = FileName().Match(list, at);
            if (!name.Success)
                return false;
            var bare = name.Groups["bare"].Success;
            var text = bare ? name.Value : name.Value[1..^1];
            at += name.Length;
            if (at == list.Length && bare)
                text = text.TrimEnd('.', '!');
            if (text.Length == 0)
                return false;
            names.Add(text);
            if (at == list.Length)
                break;
            var separator = FileSeparator().Match(list, at);
            // Two words without a separator are not two names: "a.txt corrigindo o bug".
            if (!separator.Success || at + separator.Length == list.Length)
                return false;
            at += separator.Length;
        }
        if (names.Count == 0)
            return false;
        command = order[..intro.Index];
        files = [.. names.Distinct(StringComparer.Ordinal)];
        return true;
    }

    private static char? Closing(char open) => open switch
    {
        '"' => '"', '\'' => '\'', '`' => '`', '“' => '”', '‘' => '’', '«' => '»', _ => null,
    };

    [GeneratedRegex(@"(?:,?\s+(?:com|usando)\s+(?:a\s+)?mensagem(?:\s+de\s+commit)?|,\s*mensagem|,?\s+with\s+(?:the\s+|a\s+)?(?:commit\s+)?message|,\s*message|\s+-m)(?:\s*:\s*|\s+|(?=[""'`“‘«]))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MessageIntro();

    [GeneratedRegex(@"\s(?:arquivos?|files?)\s*:?\s+(?=\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FilesIntro();

    [GeneratedRegex(@"(?:,?\s+(?:" + Push + @"|(?:sem|without)\s+push))?(?:,?\s+(?:por\s+favor|pfv|please))?[.!]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FilesEnd();

    [GeneratedRegex(@"\G(?:""[^""]+""|'[^']+'|`[^`]+`|(?<bare>[^\s,;""'`]+))", RegexOptions.CultureInvariant)]
    private static partial Regex FileName();

    [GeneratedRegex(@"\G(?:\s*,\s*(?:(?:e|and)\s+)?|\s+(?:e|and)\s+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FileSeparator();
}
