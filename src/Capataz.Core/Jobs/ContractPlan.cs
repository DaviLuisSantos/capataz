namespace Capataz.Core.Jobs;

/// <summary>Who owns the contract files of a delivery (see <see cref="Kinds.KindDefinition.ContractFiles"/>) in a plan.</summary>
public static class ContractPlan
{
    /// <summary>Whether a repository-relative path matches one of the globs, ignoring case; false for an empty list.</summary>
    public static bool Matches(string path, IReadOnlyList<string> globs) =>
        // The matcher takes an empty list as the test file defaults.
        globs.Count > 0 && TestFilePatterns.Matcher(globs)(path);

    /// <summary>
    /// The id of the only subtask that lists a contract file, or of the only subtask of the plan; null when none or more
    /// than one of several lists one.
    /// </summary>
    public static string? Owner(Plan plan, IReadOnlyList<string> globs)
    {
        if (plan.Subtasks.Count == 1)
            return plan.Subtasks[0].Id;
        var owners = plan.Subtasks.Where(s => s.Files?.Any(f => Matches(f, globs)) == true).Take(2).ToList();
        return owners.Count == 1 ? owners[0].Id : null;
    }
}
