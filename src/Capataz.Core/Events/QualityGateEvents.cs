using Capataz.Core.Contracts;

namespace Capataz.Core.Events;

public static partial class JobEventTypes
{
    public const string TaskVerdictRecorded = "team.verdict.recorded";
    public const string TeamEscalated = "team.escalated";
    public const string TeamHalted = "team.halted";
    public const string TeamResumed = "team.resumed";
}

public sealed record TaskVerdictRecorded(string SubtaskId, TaskVerdictReport Report, int ReviewRound);
public sealed record TeamEscalated(string SubtaskId, TaskVerdictReport Report, int ReviewRound);
public sealed record TeamHalted(string Source);
public sealed record TeamResumed(string Source);
