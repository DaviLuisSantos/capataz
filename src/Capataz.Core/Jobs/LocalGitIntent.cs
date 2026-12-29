using System.Text.RegularExpressions;
using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

/// <summary>
/// A request that is only about publishing what is already in the checkout. The one place that reads it: the web asks the
/// server and the job validation refuses it, because a worker in an isolated copy cannot do it.
/// </summary>
/// <param name="Commit">Commit every change of the checkout; false sends only the commits that already exist.</param>
public sealed partial record LocalGitIntent(bool Commit, bool Push)
{
    private const int MaxLength = 200;

    private const string Start =
        @"^(?:(?:please|por favor|pfv),? )?(?:(?:so|just|only) )?(?:(?:pode )?(?:faca|faz|fazer|da|de|dar|do) (?:o |um |a )?)?(?:git )?";

    private const string All =
        @"(?:(?:de|em|of) )?(?:tudo|everything|todos os arquivos|todas as (?:alteracoes|mudancas)|(?:as |minhas )?(?:alteracoes|mudancas) locais" +
        @"|all(?: (?:the|my))?(?: local)?(?: (?:changes|files))?|my(?: local)? changes|local changes)" +
        @"(?: que (?:so )?(?:esta|ta|estava|tava|estiver|tiver) (?:so )?(?:(?:no|em) )?local)?";

    private const string End = @"(?:,? (?:por favor|pfv|please))?[.!]*$";

    /// <summary>The whole text has to be the request: anything else in it ("after fixing the build") is work for an agent.</summary>
    public static LocalGitIntent? Parse(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > MaxLength)
            return null;
        var text = Spaces().Replace(AccentFolding.Fold(prompt).ToLowerInvariant(), " ").Trim();
        var commit = CommitRequest().Match(text);
        if (commit.Success)
            return new LocalGitIntent(true, commit.Groups["push"].Success);
        if (PushAll().IsMatch(text))
            return new LocalGitIntent(true, true);
        return PushCommits().IsMatch(text) ? new LocalGitIntent(false, true) : null;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(Start + @"com+it(?:a|e|ar)?(?<push> (?:e|and) (?:(?:da|de|dar|faca|faz) )?(?:o |um )?push)?(?: " + All + ")?(?(push)|(?: (?:sem|without) push)?)" + End,
        RegexOptions.CultureInvariant)]
    private static partial Regex CommitRequest();

    [GeneratedRegex(Start + "push " + All + End, RegexOptions.CultureInvariant)]
    private static partial Regex PushAll();

    [GeneratedRegex(Start + @"push(?: (?:(?:de|dos|nos|os|the|my|of) )*(?:local commits|commits(?: (?:locais|pendentes))?))?" + End,
        RegexOptions.CultureInvariant)]
    private static partial Regex PushCommits();
}
