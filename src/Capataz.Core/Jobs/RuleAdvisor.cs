using System.Text.RegularExpressions;
using Capataz.Core.Workers;

namespace Capataz.Core.Jobs;

public sealed record AdvisorInput(string Prompt, string? Conversation, IReadOnlyList<WorkerEntry> Eligible, RouteSignals Signals,
    string? PreviousWorker = null, DateTimeOffset? At = null, ModelPrice? Price = null, bool PreferIdle = false,
    bool PlanSkipSignals = false, RouterOptions? Router = null, bool LeadIsFree = false);

/// <summary>
/// Suggests an exit and a worker from fixed rules, without any call. <see cref="AdvisorSuggestion.Rule"/> holds the
/// id of the exit rule and that of the worker rule, joined by '+'. Without an eligible worker that is not direct,
/// Worker is empty and Rule holds only the exit rule.
/// </summary>
public static partial class RuleAdvisor
{
    public const string AnswerVerbs = "answer.verbs", PlanList = "plan.list", DirectSingle = "direct.single",
        DirectDefault = "direct.default", AnswerQuestion = "answer.question";

    public const string WorkerCheapest = "worker.cheapest", WorkerHistory = "worker.history", WorkerQuota = "worker.quota",
        WorkerAffinity = "worker.affinity";

    private const int MinHistoryRuns = 3;

    // Matched against lower-case text without accents.
    [GeneratedRegex(@"\b(?:check|verify|list|explain|review|status|show|describe|summari[sz]e|analy[sz]e|pending|next steps|"
        + @"verifi(?:car|que|ca)|confer(?:ir|e)|confira|listar|liste|lista|explic(?:ar|a)|explique|revis(?:ar|e|a)|"
        + @"analis(?:ar|e|a)|mostr(?:ar|e|a)|resum(?:ir|a)|descrev(?:er|a|e)|pendencias?|pendentes?|proximos passos)\b")]
    private static partial Regex ReadWords();

    [GeneratedRegex(@"\b(?:fix|implement|add|remove|rename|update|create|change|delete|refactor|migrate|write|"
        + @"corrig(?:ir|e)|corrija|consert(?:ar|e|a)|arrum(?:ar|e|a)|implement(?:ar|e|a)|adicion(?:ar|e|a)|"
        + @"acrescent(?:ar|e|a)|remov(?:er|a|e)|apag(?:ar|a)|apague|exclu(?:ir|a|i)|renome(?:ar|ie|ia)|"
        + @"atualiz(?:ar|e|a)|cri(?:ar|e|a)|alter(?:ar|e|a)|mud(?:ar|e|a)|troc(?:ar|a)|troque|refator(?:ar|e|a)|"
        + @"migr(?:ar|e|a)|escrev(?:er|a|e))\b")]
    private static partial Regex ChangeWords();

    /// <param name="plain">Lower case, without accents.</param>
    internal static bool OrdersChange(string plain) => ChangeWords().IsMatch(plain);

    // The request opens as a question and ends as one. "tem como", "por que nao" and the like ask for a change.
    [GeneratedRegex(@"^\W*(?:o ?que(?! tal)|qual|quais|como|onde|quando|quant[oa]s?|quem|cade|existem?|tem(?! como)|"
        + @"por ?que(?! nao)|what|which|how(?! about)|where|why(?! not| don)|when|who|is|are|does|do)\b[\s\S]*\?\s*$")]
    private static partial Regex Interrogative();

    // Only top-level markers: indented ones are details of an item.
    [GeneratedRegex(@"^ ?(?:[-*•]|\d+[.)])[ \t]+\S", RegexOptions.Multiline)]
    private static partial Regex ListItem();

    [GeneratedRegex(@"^#{1,6}[ \t]+\S", RegexOptions.Multiline)]
    private static partial Regex Heading();

    [GeneratedRegex(@"(?<![\w&])#(\d+)\b")]
    private static partial Regex IssueRef();

    public static AdvisorSuggestion Suggest(AdvisorInput input) => Suggest(input, new RouterOptions().WarnAtPercent);

    public static AdvisorSuggestion Suggest(AdvisorInput input, double warnAtPercent)
    {
        var prompt = input.Prompt ?? "";
        var (exit, exitRule, confidence) = PickExit(prompt);
        var (worker, workerRule) = PickWorker(input, question: exit == "answer",
            simple: exit != "plan" && PlanHeuristic.IsSimple(prompt, !string.IsNullOrWhiteSpace(input.Conversation)), warnAtPercent);
        if (exit == "direct" && exitRule == DirectSingle && workerRule == WorkerAffinity && prompt.Trim().Length < 250)
            confidence = "high";
        return new AdvisorSuggestion(exit, worker, Effort: null,
            workerRule is null ? exitRule : $"{exitRule}+{workerRule}", confidence);
    }

    private static (string Exit, string Rule, string Confidence) PickExit(string prompt)
    {
        var plain = PlainText.Fold(prompt);
        var shortPrompt = prompt.Trim().Length < 400;
        if (ReadWords().IsMatch(plain) && !ChangeWords().IsMatch(plain))
            return ("answer", AnswerVerbs, shortPrompt ? "high" : "medium");
        if (Interrogative().IsMatch(plain) && !ChangeWords().IsMatch(plain))
            return ("answer", AnswerQuestion, shortPrompt ? "high" : "medium");

        var issues = IssueRef().Matches(prompt).Select(m => m.Groups[1].Value).Distinct().Count();
        if (IsList(prompt, issues))
            return ("plan", PlanList, issues >= 2 ? "high" : "medium");

        return ("direct", PlanHeuristic.ShouldSkipPlan(prompt, out _) ? DirectSingle : DirectDefault, "medium");
    }

    /// <summary>
    /// Several issues, or a list of items. A list under headings or about a single issue details one change.
    /// </summary>
    private static bool IsList(string prompt, int issues)
    {
        if (issues >= 2)
            return true;

        return issues == 0 && !Heading().IsMatch(prompt) && ListItem().Matches(prompt).Count >= 2;
    }

    /// <summary>
    /// The cheapest worker (or matching thread worker affinity), after leaving out those near quota and then failing ones.
    /// The SimpleOnly workers come first for a simple task and last for the others.
    /// </summary>
    private static (string Worker, string? Rule) PickWorker(AdvisorInput input, bool question, bool simple, double warnAtPercent)
    {
        // Inside a peak window "dsh" costs more (its price's multiplier); quota that would be lost at the reset costs nothing.
        var all = ProviderRanking.Rank(input.Eligible.Where(w => !w.Direct),
            new RankContext(DshPrice: input.Price, At: input.At, Quotas: input.Signals.Quotas, PreferIdle: input.PreferIdle,
                PlanSkipSignals: input.PlanSkipSignals, Simple: simple, Order: input.Router?.OrderFor(simple), LeadIsFree: input.LeadIsFree)).ToList();
        if (all.Count == 0)
            return ("", null);

        bool Usable(WorkerEntry w) =>
            !NearQuota(w, input.Signals.Quotas, warnAtPercent) && !OftenFails(w, input.Signals.History, question);

        // The thread keeps its worker unless one that suits the difficulty of this task better can take it.
        if (!string.IsNullOrWhiteSpace(input.PreviousWorker)
            && all.FirstOrDefault(w => Is(w.Name, input.PreviousWorker)) is { } affinity
            && Usable(affinity)
            && (affinity.SimpleOnly == simple || !all.Any(w => w.SimpleOnly == simple && Usable(w))))
            return (affinity.Name, WorkerAffinity);

        var free = OrAll(all, w => !NearQuota(w, input.Signals.Quotas, warnAtPercent));
        var chosen = OrAll(free, w => !OftenFails(w, input.Signals.History, question))[0];

        var rule = chosen == all[0] ? WorkerCheapest : chosen == free[0] ? WorkerQuota : WorkerHistory;
        return (chosen.Name, rule);
    }

    /// <summary>The workers that pass; all of them when none does.</summary>
    private static List<WorkerEntry> OrAll(List<WorkerEntry> workers, Func<WorkerEntry, bool> passes)
    {
        var passed = workers.Where(passes).ToList();
        return passed.Count > 0 ? passed : workers;
    }

    private static bool NearQuota(WorkerEntry worker, IReadOnlyList<QuotaSignal> quotas, double warnAtPercent) =>
        worker.QuotaSource is { } source
        && quotas.Any(q => (Is(q.Worker, worker.Name) || Is(q.Worker, source)) && q.PacedPercent >= warnAtPercent);

    /// <summary>
    /// Under half of success in runs of the same kind in this repository, even at the top of the Wilson interval, so a
    /// few unlucky runs do not ban a worker.
    /// </summary>
    private static bool OftenFails(WorkerEntry worker, IReadOnlyList<HistorySignal> history, bool question)
    {
        var same = history.Where(h => h.ThisRepo && h.Question == question && Is(h.Worker, worker.Name)).ToList();
        return same.Sum(h => h.Runs) >= MinHistoryRuns && same.All(h => h.WilsonHigh < 0.5);
    }

    private static bool Is(string worker, string name) => string.Equals(worker, name, StringComparison.OrdinalIgnoreCase);
}
