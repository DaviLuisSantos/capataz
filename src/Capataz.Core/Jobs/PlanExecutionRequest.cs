using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>
/// A follow-up that asks to carry out an earlier plan ("agora execute o plano", "pode fazer as 3"). Such work has
/// several steps, so it goes to the lead instead of running as one direct task, and the lead splits it in parallel waves.
/// </summary>
public static partial class PlanExecutionRequest
{
    private const string Verbs = @"(execut\w*|implement\w*|apli(c|qu)\w*|siga|seguir|run|carry\s+out|follow)";

    [GeneratedRegex(@"\b" + Verbs + @"\b.{0,40}\b(plano|plan)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NamesThePlan();

    /// <summary>The whole request is only the order to go ahead, so what it refers to is the previous request.</summary>
    [GeneratedRegex(@"^\W*((agora|então|entao|ok|sim|pode|now)\W+)*(execut(e|ar|a)|implement(e|ar|a)|run it|go ahead)(\W+(tudo|isso|it))?\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex BareGoAhead();

    [GeneratedRegex(@"\b(plan|plane[jg]\w*|plano)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AboutAPlan();

    /// <summary>
    /// A short order to do what the previous answer proposed ("pode fazer as 3", "faz tudo", "manda ver", "do all of
    /// them"): it means something only next to an answer that lists the steps. Past the verb it must point back at them
    /// (tudo, as 3, o recomendado), so "faz o botão azul" is not one.
    /// </summary>
    [GeneratedRegex(@"^\W*((agora|então|entao|ok|sim|beleza|blz|now|yes)\W+)*(pode\W+)?(faz(er|e)?|fa[cç]a|execut\w*|implement\w*|apli(c|qu)\w*|segu(e|ir)|manda\W+ver|bora|vai|do|go\W+ahead|carry\W+out)(\W*$|\b.{0,40}\b(tudo|todas?|todos|isso|ess[ae]s|\d+|recomendad\w*|sugerid\w*|propost\w*|all|them|it|everything)\b.{0,80}$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ShortGoAhead();

    /// <summary>A heading or line that opens one step of a plan: "### 1.", "2)", "Fase 2", "Etapa 1", "Onda 0", "Step 3".</summary>
    [GeneratedRegex(@"^[ \t]*(#{1,6}[ \t]*)?(\*\*)?((\d{1,2}[.)])|((fase|etapa|onda|passo|phase|step|wave)[ \t]+\d{1,2}\b))", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex StepLine();

    /// <summary>Steps an answer needs to count as a plan.</summary>
    public const int MinPlanSteps = 3;

    public static bool Matches(string prompt, string previousPrompt, string? previousAnswer = null) =>
        NamesThePlan().IsMatch(prompt)
        || (BareGoAhead().IsMatch(prompt) && AboutAPlan().IsMatch(previousPrompt))
        || (prompt.Length <= 200 && ShortGoAhead().IsMatch(prompt) && LooksLikeAPlan(previousAnswer));

    /// <summary>The answer lists at least <see cref="MinPlanSteps"/> numbered steps, phases or waves.</summary>
    public static bool LooksLikeAPlan(string? answer) =>
        !string.IsNullOrWhiteSpace(answer) && StepLine().Matches(answer).Count >= MinPlanSteps;
}
