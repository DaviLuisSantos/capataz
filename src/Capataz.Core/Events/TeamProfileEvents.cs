using Capataz.Core.Contracts;

namespace Capataz.Core.Events;

public static partial class JobEventTypes
{
    public const string TeamCreated = "team.created";
}

public sealed record TeamCreated(TeamProfile Profile, LeadSnapshot Lead);
