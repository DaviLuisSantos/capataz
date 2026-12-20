using System.Text.RegularExpressions;
using Capataz.Core.Workers;

namespace Capataz.Core.Memory;

/// <summary>The entry gate of the repository memory: says why a candidate lesson must not be stored.</summary>
public static partial class MemoryGate
{
    /// <summary>A failure of the operation (quota, network, a worker that stopped), not of the repository.</summary>
    public const string Operational = "operational";

    /// <summary>No cited file exists in the commit of the job.</summary>
    public const string NoCitation = "no_citation";

    /// <summary>A restriction of that one request ("only the CLI"), not a lesson about the repository.</summary>
    public const string RequestScope = "request_scope";

    public const string Secret = "secret";

    /// <param name="text">The lesson, with its reason when it has one.</param>
    /// <param name="citations">The cited files that exist in the commit.</param>
    /// <param name="request">The prompt of the job the lesson came from.</param>
    /// <param name="trigger">What started the repair the lesson came from; null for a critic finding.</param>
    /// <returns>Null when the lesson may be stored, else one of the reasons above.</returns>
    public static string? Reject(
        string text, IReadOnlyList<MemoryCitation> citations, string? request = null, string? trigger = null)
    {
        if (IsOperational(text) || IsOperational(trigger) || WorkerTemplate().IsMatch(text.Trim()))
            return Operational;
        if (IsRequestScope(text, request))
            return RequestScope;
        if (!string.Equals(SecretMask.Apply(text), text, StringComparison.Ordinal))
            return Secret;
        return citations.Count == 0 ? NoCitation : null;
    }

    private static bool IsOperational(string? text) =>
        !string.IsNullOrWhiteSpace(text)
        && (FailureCategoryClassifier.Classify(text) != FailureCategory.Other || OperationWords().IsMatch(text));

    private static bool IsRequestScope(string text, string? request)
    {
        if (ScopeOrder().IsMatch(text))
            return true;
        // "only" alone is also how a fact is told: it takes the request to have asked for the same limit.
        if (request is null || !ScopeWord().IsMatch(text) || !(ScopeWord().IsMatch(request) || ScopeOrder().IsMatch(request)))
            return false;
        var terms = SearchText.Terms(text, null);
        var asked = SearchText.Terms(request, null).ToHashSet(StringComparer.Ordinal);
        return terms.Count > 0 && terms.Count(asked.Contains) * 2 >= terms.Count;
    }

    [GeneratedRegex(@"no_changes|max_steps|stuck_loop|\b503\b|timeout|\b(?:cancelamento|cancelado|canceled|cancelled)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OperationWords();

    // "<files>: <trigger> corrigido por <worker>" and "<files>: falha <trigger> (...)": who fixed what is statistics.
    [GeneratedRegex(
        @"(?:^|:\s|\b(?:build_failed|test_failed|merge_conflict|falha)\s)corrigido por [\w.\-]+\.?$"
        + @"|(?:^|:\s)falha (?:build_failed|test_failed|merge_conflict|falha)(?:\s\(|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkerTemplate();

    [GeneratedRegex(
        @"\b(?:não|nao)\s+(?:mexer|manipular|alterar|modificar|tocar|editar|mexa|manipule|altere|modifique|toque|edite)\b"
        + @"|\b(?:do not|don't)\s+(?:touch|modify|edit|change)\b"
        + @"|\bfoc(?:ar|ado|ada|ando|ue)\b(?:\s+\p{L}+mente)?\s+(?:em|no|na|nos|nas)\b"
        + @"|\bfocus(?:ing|ed)?\s+(?:only|exclusively|solely)\s+on\b|(?:^|[.;:]\s*)focus on\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScopeOrder();

    [GeneratedRegex(@"\b(?:somente|apenas|exclusivamente|só|only)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ScopeWord();
}
