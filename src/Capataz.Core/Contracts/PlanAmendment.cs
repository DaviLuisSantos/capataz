namespace Capataz.Core.Contracts;

/// <summary>A change made to the plan of a job that is running.</summary>
/// <param name="Number">Counts from 1 in the job.</param>
/// <param name="Trigger">What asked for it: one of <see cref="AmendmentTriggers"/>.</param>
/// <param name="Replaced">Subtasks of the plan with new files or dependencies, under the same id. One that had ended runs again.</param>
/// <param name="Dropped">Ids that left the plan. No id is ever used again: it names the branch.</param>
/// <param name="Reason">What the worker asked for, or why its subtask failed.</param>
/// <param name="Usage">The call that wrote the new subtasks; null when a rule wrote them.</param>
/// <param name="Subtask">The subtask that caused it.</param>
public sealed record PlanAmendment(
    int Number,
    string Trigger,
    IReadOnlyList<Subtask> Added,
    IReadOnlyList<Subtask> Replaced,
    IReadOnlyList<string> Dropped,
    string Reason,
    LeadUsage? Usage = null,
    string? Subtask = null);

/// <summary>Written in the events: never renamed.</summary>
public static class AmendmentTriggers
{
    /// <summary>The worker needs a file that belongs to no other subtask.</summary>
    public const string FreeFile = "free_file";
    /// <summary>The worker needs a file of another subtask: it goes on after that one.</summary>
    public const string OwnedFile = "owned_file";
    /// <summary>The same, when the other one waits for it: what both leave goes to a new subtask.</summary>
    public const string JoinedFile = "joined_file";
    /// <summary>The worker left part of its subtask undone.</summary>
    public const string Partial = "partial";
    /// <summary>The worker found work that no subtask has.</summary>
    public const string MissingTask = "missing_task";
    /// <summary>The subtask failed for good while others wait for it.</summary>
    public const string Failure = "failure";
    /// <summary>The subtask failed for good and was too large: smaller ones take its place, also when nobody waits for it.</summary>
    public const string Shrink = "shrink";
    /// <summary>The subtask changed files it had not declared: who has them and did not start yet waits for it.</summary>
    public const string OutsideScope = "outside_scope";

    /// <summary>The new subtasks were written by a model.</summary>
    public static bool ByModel(string trigger) => trigger is Partial or MissingTask or Failure or Shrink;

    /// <summary>The new subtasks take the place of the one that caused them.</summary>
    public static bool Replaces(string? trigger) => trigger is Failure or Shrink;
}

public static class PlanAmender
{
    /// <summary>The plan with the amendment in it: the new subtasks go last, and nothing waits any more for one that was dropped.</summary>
    public static Plan Apply(Plan plan, PlanAmendment amendment)
    {
        var replaced = amendment.Replaced.ToDictionary(s => s.Id);
        var subtasks = plan.Subtasks
            .Where(s => !amendment.Dropped.Contains(s.Id))
            .Select(s => replaced.GetValueOrDefault(s.Id) ?? s)
            .Concat(amendment.Added)
            .Select(s => s.DependsOn.Any(amendment.Dropped.Contains)
                ? s with { DependsOn = [.. s.DependsOn.Where(d => !amendment.Dropped.Contains(d))] }
                : s);
        return plan with { Subtasks = [.. subtasks] };
    }
}
