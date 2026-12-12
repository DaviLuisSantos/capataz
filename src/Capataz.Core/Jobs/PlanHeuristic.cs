using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>Decides whether a prompt is small enough to skip the planning call.</summary>
public static partial class PlanHeuristic
{
    private const int MaxChars = 300;
    private const int MaxFiles = 2;

    private static readonly string[] BroadWords =
    [
        // Stems, so every inflection matches (renomeie, refatore, migrating...).
        "renam", "renome", "refactor", "refator", "migrat", "migra",
        "todo o projeto", "whole project", "all files", "arquitetura", "architecture",
        "e depois", "and then", "também", "tambem", "also",
    ];

    [GeneratedRegex(@"^\s*(?:[-*•]|\d+[.)])\s+", RegexOptions.Multiline)]
    private static partial Regex ListMarker();

    [GeneratedRegex(@"[.!?]+\s+\S")]
    private static partial Regex SentenceBreak();

    [GeneratedRegex(@"(?<![\w.])[\w./\\-]*\w\.[A-Za-z][A-Za-z0-9]{0,5}\b(?![\w(])")]
    private static partial Regex FileRef();

    // Package-manager commands, and "install/add/adicionar/instalar ... package/dependency/library/pacote/dependência/
    // biblioteca/nuget/npm/crate/gem" in English or Portuguese.
    [GeneratedRegex(
        @"\b(?:npm\s+(?:i|install|add)|yarn\s+add|pnpm\s+(?:add|i|install)|bun\s+add|dotnet\s+add\s+(?:\S+\s+)?(?:package|reference)|nuget\s+install|install-package|pip3?\s+install|poetry\s+add|uv\s+(?:add|pip\s+install)|cargo\s+add|go\s+get|gem\s+install|bundle\s+add|composer\s+require|apt(?:-get)?\s+install|brew\s+install)\b"
        + @"|\b(?:install|instal[ae]r?|instale|add|adicion[ae]r?|adicione|inclu[ai]r?|inclua)\b[^.;\n]{0,40}?\b(?:packages?|dependenc(?:y|ies)|librar(?:y|ies)|pacotes?|depend[eê]ncias?|bibliotecas?|nuget|npm|pypi|crates?|gems?)\b"
        + @"|\b(?:new|nova|novo)\s+(?:dependenc(?:y|ies)|depend[eê]ncias?|packages?|pacotes?|librar(?:y|ies)|bibliotecas?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DependencyRequest();

    // Work a small free model tends to get wrong, matched against lower-case text without accents.
    [GeneratedRegex(@"\b(?:pes+quis|research|investig|analis|analy[sz]|benchmark|concorren|concurren|race condition|deadlock|"
        + @"seguranca|security|vulnerab|performance|desempenho|otimiz|optimi[sz]|algorit|reescrev|rewrite|redesign|redesenh|"
        + @"reestrutur|restructur|intermiten|flaky|root cause|causa raiz)|\b(?:planos?|plans?|issues?)\b|(?<![\w&])#\d+\b")]
    private static partial Regex HardWork();

    // A follow-up that only points at the conversation: how hard it is cannot be told from the prompt.
    [GeneratedRegex(@"\b(?:isso|isto|disso|nisso|aquilo|it|this|that|go ahead|continu[ea]r?|prossiga|prosseguir|execut[ea]r?)\b")]
    private static partial Regex RefersBack();

    /// <summary>
    /// Whether a small free model should manage the task: one short action (<see cref="ShouldSkipPlan"/>), no new
    /// dependency, no sign of harder work (research, analysis, concurrency, security, an issue...) and, inside a
    /// conversation, a prompt that says by itself what to do.
    /// </summary>
    public static bool IsSimple(string? prompt, bool inConversation = false)
    {
        if (!ShouldSkipPlan(prompt ?? "", out _) || AddsDependency(prompt))
            return false;
        var plain = PlainText.Fold(prompt!);
        return !HardWork().IsMatch(plain) && !(inConversation && RefersBack().IsMatch(plain));
    }

    /// <summary>
    /// Whether the prompt asks to add or install a package (npm i, dotnet add package, pip install, "adicionar
    /// dependência", "add the X library"...): a new dependency is a change the plan-skip signals never skip.
    /// </summary>
    public static bool AddsDependency(string? prompt) =>
        !string.IsNullOrWhiteSpace(prompt) && DependencyRequest().IsMatch(prompt);

    /// <summary>
    /// The plan-skip signals of a prompt: <see cref="ShouldSkipPlan"/>, a repository with at least
    /// <paramref name="minApproved"/> (at least 1) approved jobs, and no new dependency.
    /// </summary>
    public static PlanSignals Signals(string prompt, int approvedJobs, int minApproved) =>
        new(ShouldSkipPlan(prompt, out _), approvedJobs >= Math.Max(1, minApproved), approvedJobs, !AddsDependency(prompt));

    public static bool ShouldSkipPlan(string prompt, out string reason)
    {
        var text = (prompt ?? "").Trim();
        if (text.Length == 0)
        {
            reason = "empty prompt";
            return false;
        }

        if (text.Length > MaxChars)
        {
            reason = $"prompt has {text.Length} characters (> {MaxChars})";
            return false;
        }

        if (text.Contains('\n') || text.Contains('\r'))
        {
            reason = "prompt spans more than one line";
            return false;
        }

        if (ListMarker().IsMatch(text))
        {
            reason = "prompt has list markers";
            return false;
        }

        if (SentenceBreak().IsMatch(text))
        {
            reason = "prompt has more than one sentence";
            return false;
        }

        foreach (var word in BroadWords)
        {
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
            {
                reason = $"prompt mentions a broad change (\"{word}\")";
                return false;
            }
        }

        var files = FileRef().Matches(text).Select(m => m.Value.Trim('.', ',', ';', ':', '"', '\'', '`', '(', ')'))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (files > MaxFiles)
        {
            reason = $"prompt cites {files} files (> {MaxFiles})";
            return false;
        }

        reason = "short single-action prompt with few files";
        return true;
    }
}
