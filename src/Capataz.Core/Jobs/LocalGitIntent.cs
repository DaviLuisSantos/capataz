using System.Text.RegularExpressions;
using Capataz.Core.Api;
using Capataz.Core.Contracts;

namespace Capataz.Core.Jobs;

/// <summary>
/// A request that is only about publishing what is already in the checkout. The one place that reads it: every client asks
/// the server and the job validation refuses it, because a worker in an isolated copy cannot do it.
/// </summary>
/// <param name="Commit">Commit the changes of the checkout; false sends only the commits that already exist.</param>
/// <param name="Staged">Commit only what is in the index.</param>
public sealed partial record LocalGitIntent(bool Commit, bool Push, bool Staged = false)
{
    private const int MaxLength = 200;

    private const string Polite = @"(?:(?:please|por favor|pfv),? )?";

    private const string Start =
        "^" + Polite + @"(?:(?:so|just|only) )?(?:(?:pode )?(?:faca|faz|fazer|da|de|dar|do) (?:o |um |a )?)?(?:git )?";

    private const string All =
        @"(?:(?:de|em|of) )?(?:tudo|everything|todos os arquivos|todas as (?:alteracoes|mudancas)|(?:as |minhas )?(?:alteracoes|mudancas) locais" +
        @"|all(?: (?:the|my))?(?: local)?(?: (?:changes|files))?|my(?: local)? changes|local changes)" +
        @"(?: que (?:so )?(?:esta|ta|estava|tava|estiver|tiver) (?:so )?(?:(?:no|em) )?local)?";

    private const string Index =
        @"(?:(?:so|apenas|somente|only|just) )?(?:(?:de|do|da|dos|das|o|os|as|the|my) )*(?:(?:que|what(?:'s| is)?) )?(?:(?:alteracoes|mudancas|arquivos|changes|files) )?" +
        @"(?:que )?(?:ja )?(?:(?:esta|ta|estao|tao|estava|tava|estiver) )?(?:ja )?(?:(?:no|em|in|in the) )?" +
        @"(?:staged|stage|index|indice|staging area|stagead[oa]s?)(?: (?:changes|files))?";

    private const string AndPush = @" (?:e|and) (?:(?:da|de|dar|faca|faz) )?(?:o |um )?push";

    private const string End = @"(?:,? (?:por favor|pfv|please))?[.!]*$";

    /// <summary>The whole text has to be the request: anything else in it ("after fixing the build") is not this.</summary>
    public static LocalGitIntent? Parse(string? prompt) => Normalize(prompt) is { } text ? ParseText(text) : null;

    /// <summary>
    /// The text asks for a commit or push of the checkout together with something else, or in a way Capataz cannot follow.
    /// It is neither carried out nor turned into a job: the user is told to send the two apart.
    /// </summary>
    public static bool IsMixed(string? prompt)
    {
        if (Parse(prompt) is not null || Normalize(prompt?.Trim().Replace("\n", " ; ")) is not { } text || Asking().IsMatch(text))
            return false;
        // "pull e push" is a request of its own, which the server runs as a job (GitSyncer).
        if (GitSyncRequest.Parse(prompt) is not null)
            return false;
        if (Detailed().IsMatch(text) || (WithoutPush().Match(text) is { Success: true } without && ParseText(text[..without.Index]) is not null))
            return true;
        var clauses = Separators().Split(text).Select(c => c.Trim()).Where(c => c.Length > 0).ToList();
        for (var i = 0; i < clauses.Count; i++)
        {
            if (ParseText(clauses[i]) is null)
                continue;
            if (!Bare().IsMatch(clauses[i]))
                return true;
            // A lone "commit" or "push" may be a noun ("pull, push and commit buttons"): it counts next to a plain order.
            var others = clauses.Where((_, other) => other != i).ToList();
            if (text.Contains("&&") || others.All(c => ParseText(c) is not null || (Order().IsMatch(c) && !GitWords().IsMatch(c))))
                return true;
        }
        return false;
    }

    /// <summary>Why the text cannot be work for an agent; null when it can.</summary>
    public static string? Refusal(string? prompt) =>
        Parse(prompt) is not null
            ? "A worker has an isolated copy and cannot commit or push your checkout. Send this request to POST /local-git "
              + "(capataz_local_git in MCP, capataz run in the CLI), which shows what it would do and asks for a confirmation."
            : IsMixed(prompt) ? LocalGitBlocks.MixedMessage : null;

    private static string? Normalize(string? prompt) =>
        string.IsNullOrWhiteSpace(prompt) || prompt.Length > MaxLength
            ? null
            : Spaces().Replace(AccentFolding.Fold(prompt).ToLowerInvariant(), " ").Trim();

    private static LocalGitIntent? ParseText(string text)
    {
        var staged = StagedRequest().Match(text);
        if (staged.Success)
            return new LocalGitIntent(true, staged.Groups["push"].Success, Staged: true);
        var commit = CommitRequest().Match(text);
        if (commit.Success)
            return new LocalGitIntent(true, commit.Groups["push"].Success);
        if (PushAll().IsMatch(text))
            return new LocalGitIntent(true, true);
        return PushCommits().IsMatch(text) ? new LocalGitIntent(false, true) : null;
    }

    private const string CommitVerb = @"com+it(?:a|e|ar)?";

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(Start + CommitVerb + "(?<push>" + AndPush + ")? " + Index + "(?<push>" + AndPush + ")?(?(push)|(?: (?:sem|without) push)?)" + End,
        RegexOptions.CultureInvariant)]
    private static partial Regex StagedRequest();

    [GeneratedRegex(Start + CommitVerb + "(?<push>" + AndPush + ")?(?: " + All + "(?<push>" + AndPush + ")?)?(?(push)|(?: (?:sem|without) push)?)" + End,
        RegexOptions.CultureInvariant)]
    private static partial Regex CommitRequest();

    [GeneratedRegex(Start + "push " + All + End, RegexOptions.CultureInvariant)]
    private static partial Regex PushAll();

    [GeneratedRegex(Start + @"push(?: (?:(?:de|dos|nos|os|the|my|of) )*(?:local commits|commits(?: (?:locais|pendentes))?))?" + End,
        RegexOptions.CultureInvariant)]
    private static partial Regex PushCommits();

    /// <summary>A question about Git, not an order.</summary>
    [GeneratedRegex(@"\?\s*$|^(?:como|o que|qual|quais|quando|por ?que|what|how|why|when|which|explain|explique|explica)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Asking();

    /// <summary>A commit with a message or of chosen files, which is not supported.</summary>
    [GeneratedRegex(Start + CommitVerb + "(?:" + AndPush + ")?(?: " + All + @")? (?:com (?:a )?mensagem|with (?:the |a )?message|-m|(?:(?:so|apenas|somente) )?dos? arquivos?|only (?:the )?files?)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex Detailed();

    [GeneratedRegex(@" (?:sem|without) push[.!]*$", RegexOptions.CultureInvariant)]
    private static partial Regex WithoutPush();

    [GeneratedRegex(@"&&|[,;:]|[.!](?= |$)|\b(?:e|and|then|depois(?: de)?|antes(?: de)?|after|before|apos)\b", RegexOptions.CultureInvariant)]
    private static partial Regex Separators();

    [GeneratedRegex(@"^(?:git )?(?:com+it|push)$", RegexOptions.CultureInvariant)]
    private static partial Regex Bare();

    [GeneratedRegex("^" + Polite + @"(?:pode )?(?:corrig|consert|arrum|implement|adicion|cri[ae]|refator|refactor|atualiz|ajust|remov|delet|apag|mud[ae]|melhor|resolv|escrev|rod[ae]|test[ae]|fix|add|updat|chang|improv|solve|write|make|run|build|creat)",
        RegexOptions.CultureInvariant)]
    private static partial Regex Order();

    [GeneratedRegex(@"\b(?:git|pull|push|fetch|merge|rebase|stash|branch|branches|tag|tags|com+its?|git add|and add|botao|botoes|buttons?)\b", RegexOptions.CultureInvariant)]
    private static partial Regex GitWords();
}
