using Capataz.Core.Contracts;

namespace Capataz.Core.Events;

public static partial class JobEventTypes
{
    public const string TeamMemberAdded = "team.member.added";
    public const string TeamMemberRemoved = "team.member.removed";
    public const string SubtaskReassigned = "subtask.reassigned";
    public const string TeamTaskCreated = "team.task.created";
    public const string TeamTaskUpdated = "team.task.updated";
    public const string TeamMessageSent = "team.message.sent";
    public const string TeamMessageRead = "team.message.read";
    public const string TeamMemberSession = "team.member.session";
}

public sealed record TeamMemberAdded(TeamMemberSpec Member);
public sealed record TeamMemberRemoved(string MemberId);
public sealed record SubtaskReassigned(string SubtaskId, string? Assignee, string? PriorAttemptId = null);
public sealed record TeamTaskCreated(Subtask Subtask);
public sealed record TeamTaskUpdated(string SubtaskId, string AttemptId, string Status, string? Report = null);
public sealed record TeamMessageSent(TeamMessage Message);
public sealed record TeamMessageRead(string MessageId, string MemberId, DateTimeOffset ReadAt);
public sealed record TeamMemberSession(MemberSession Session, string? Summary = null);
