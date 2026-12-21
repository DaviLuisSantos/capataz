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
        if (IsOperational(text) || IsOperational(trigger) || WorkerTemplate().IsMatch(text.Trim())
            || WorkerStatistic().IsMatch(text))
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
        if (ScopeOrder().IsMatch(text) || RequestOutcome().IsMatch(text))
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

    private const string WorkerName =
        @"\b(?:claude|codex|agy|antigravity|gemini|opencode|copilot|dsh|deepseek|ollama|openrouter)(?:-[\w.]+)*\b";

    // The same in free text: a worker as the author of a fix ("corrigido usando agy-gemini", "claude corrigiu") or the
    // quota it had left ("AGY abaixo de 10%"). Naming a worker is fine: this very repository has code about them.
    [GeneratedRegex(
        @"\b(?:corrigid[oa]s?|resolvid[oa]s?|feit[oa]s?|fixed|resolved|solved)\s+(?:usando|por|pelo|pela|com|using|by|with)\s+(?:o\s+|a\s+)?" + WorkerName
        + "|" + WorkerName + @"\s+(?:corrigiu|resolveu|consertou|fixed|resolved|solved)\b"
        + "|" + WorkerName + @"\s+(?:abaixo|acima|below|above|under|over)\s+(?:de\s+)?\d+\s*%",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkerStatistic();

    // Alone it may be about code ("read outside the scope of the transaction"): it counts next to a change or the request.
    private const string OutOfScope = @"(?:fora d[oe] escopo|out of scope|outside(?: of)? (?:the )?scope)\b";

    // What that one job left undone or was told to leave out, not how the repository works.
    [GeneratedRegex(
        @"\b(?:tocar|toque|mexer|mexa|alter\w+|modific\w+|edit\w+|mudar|mudanças?|touch\w*|chang\w+|modif\w+)\b[^.;\n]*\b" + OutOfScope
        + "|" + OutOfScope + @"\s+(?:d[oa]|of the)\s+(?:pedido|tarefa|job|issue|request|task)\b"
        + @"|\b(?:não|nao)\s+(?:resolveu|resolve|corrigiu|corrige|atendeu|atende)\s+(?:\p{L}+\s+)?issues?\b"
        + @"|\b(?:did not|didn't|does not|doesn't)\s+(?:resolve|fix|address|close)\s+(?:\p{L}+\s+)?issues?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RequestOutcome();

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
