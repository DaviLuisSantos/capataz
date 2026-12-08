using System.Text.RegularExpressions;

namespace Capataz.Core.Jobs;

/// <summary>
/// A follow-up that asks to carry out an earlier plan ("agora execute o plano"). Such work has several steps, so it goes
/// to the lead instead of running as one direct task.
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

    public static bool Matches(string prompt, string previousPrompt) =>
        NamesThePlan().IsMatch(prompt) || (BareGoAhead().IsMatch(prompt) && AboutAPlan().IsMatch(previousPrompt));
}
