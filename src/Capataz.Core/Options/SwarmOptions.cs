namespace Capataz.Core;

/// <summary>A job whose plan was split in several subtasks.</summary>
public sealed class SwarmOptions
{
    /// <summary>
    /// off: the plan runs as the lead wrote it. on: the lead gets the central files of the repository, and subtasks whose files
    /// always change together run one after the other. auto: the same, and a plan that gains little from the split runs in sequence.
    /// </summary>
    public string Mode { get; set; } = "off";

    /// <summary>Most subtasks of one job that run at the same time, with Mode auto or on.</summary>
    public int MaxImplementers { get; set; } = 4;

    /// <summary>
    /// With Mode auto or on, how many read-only explorers look at the repository at the same time before the lead plans, each for
    /// one thing (1 to 8; 0 = none). Also the most that explore for a plan that only had exploration, in any mode.
    /// </summary>
    public int Explorers { get; set; } = 3;

    /// <summary>With Mode auto, the least the split must gain: the work of all the subtasks divided by their longest chain.</summary>
    public double MinSpeedup { get; set; } = 1.5;

    /// <summary>With Mode auto or on, how many times the plan may change while the job runs (0 = never).</summary>
    public int MaxAmendments { get; set; } = 3;

    /// <summary>The most subtasks those changes add to a job, all together.</summary>
    public int MaxAddedSubtasks { get; set; } = 8;

    /// <summary>
    /// When a subtask changes files it had not declared. warn: the job only tells it. replan: the subtasks that did not start yet
    /// and have those files, or write the same resource, wait for its work.
    /// </summary>
    public string OutOfScope { get; set; } = SwarmOutOfScope.Warn;

    /// <summary>Delivers the subtasks that succeeded when others failed; the job ends as partial, is never merged on its own and can be resumed.</summary>
    public bool PartialDelivery { get; set; }

    /// <summary>automatic: execute the plan immediately; staged: wait for approval before execution.</summary>
    public string Approval { get; set; } = "automatic";

    /// <summary>The most members a team may have.</summary>
    public int MaxMembers { get; set; } = 8;

    /// <summary>The most levels of nested delegation a member may create; zero disables it.</summary>
    public int MemberMaxDepth { get; set; } = 0;

    /// <summary>Enables the /team command in interactive sessions.</summary>
    public bool SlashCommand { get; set; } = true;

    /// <summary>Enables direct messages between team members.</summary>
    public bool MailboxEnabled { get; set; } = false;

    /// <summary>The most review rounds before a team escalates for human input.</summary>
    public int MaxReviewRounds { get; set; } = 3;
}

/// <summary>The values of <see cref="SwarmOptions.OutOfScope"/>.</summary>
public static class SwarmOutOfScope
{
    public const string Warn = "warn";
    public const string Replan = "replan";
}
