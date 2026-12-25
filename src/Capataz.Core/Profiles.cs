using Capataz.Core.Routing;
using Capataz.Core.Workers;

namespace Capataz.Core;

public static class Profiles
{
    public const string Auto = "auto", Multi = "multi", ClaudeOnly = "claude-only";

    private const string Claude = "claude";

    private const string ClaudeDescription =
        "Claude Code. Choose model and effort by difficulty: haiku for trivial edits, sonnet for normal work, opus for hard or risky work. No shell, no network.";

    /// <summary>
    /// The profile is on when asked for, or, with "auto", when no worker other than Claude is enabled
    /// (built-ins plus the configured ACP and Antigravity ones).
    /// </summary>
    public static bool IsSingleProvider(CapatazOptions o, out string? workerName)
    {
        if (string.Equals(o.Profile, ClaudeOnly, StringComparison.OrdinalIgnoreCase))
        {
            workerName = Claude;
            return true;
        }
        if (!string.Equals(o.Profile, Auto, StringComparison.OrdinalIgnoreCase))
        {
            workerName = null;
            return false;
        }
        var enabled = WorkerDefaults.KnownNames(o)
            .Where(n => WorkerDefaults.IsEnabled(n, o) && WorkerDefaults.IsAutomatic(n, o)
                        && !(string.Equals(n, "gemini", StringComparison.OrdinalIgnoreCase) && !o.Gemini.Enabled))
            .ToList();
        if (enabled.Count == 1)
        {
            workerName = enabled[0];
            return true;
        }
        workerName = null;
        return false;
    }

    public static bool IsClaudeOnly(CapatazOptions o) =>
        IsSingleProvider(o, out var single) && string.Equals(single, Claude, StringComparison.OrdinalIgnoreCase);

    /// <summary>Applies the profile's overrides; values the user configured are kept. No-op outside the profile.</summary>
    public static void Apply(CapatazOptions o)
    {
        if (!IsSingleProvider(o, out var single) || string.IsNullOrWhiteSpace(single)) return;

        if (!o.Workers.TryGetValue(single, out var entry))
            o.Workers[single] = entry = new WorkerEntryOptions();
        entry.Direct ??= false;
        entry.CheapRepair ??= true;
        if (string.Equals(single, Claude, StringComparison.OrdinalIgnoreCase))
            entry.Description ??= ClaudeDescription;

        var routing = o.Router.Multidimensional;
        if (!string.Equals(routing.Mode, RoutingModes.Active, StringComparison.OrdinalIgnoreCase))
            routing.Mode = RoutingModes.Active;

        foreach (var action in new[] { RouteAction.Direct, RouteAction.Subtask, RouteAction.Answer, RouteAction.Plan })
        {
            if (!routing.Actions.TryGetValue(action.ToString(), out var policy))
                routing.Actions[action.ToString()] = policy = new ActionPolicyOptions();
            policy.WeighAllEfforts ??= true;
            policy.WeighAllModels ??= true;
        }
    }
}

public static class Complexities
{
    public const string Trivial = "trivial", Simple = "simple", Moderate = "moderate", Complex = "complex";
    public static readonly string[] All = [Trivial, Simple, Moderate, Complex];
}
