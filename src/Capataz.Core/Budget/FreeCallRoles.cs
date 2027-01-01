namespace Capataz.Core.Budget;

/// <summary>What a free call of a job is made for, as kept in its record: these names are not renamed.</summary>
internal static class FreeCallRoles
{
    /// <summary>The lead, and what runs to prepare its plan: explorers and web research.</summary>
    internal const string Plan = "plan";

    /// <summary>The run of a subtask, its scout included, or a direct answer.</summary>
    internal const string Worker = "worker";

    internal const string Repair = "repair";

    /// <summary>The critics: diff, text and visual.</summary>
    internal const string Review = "review";
}
