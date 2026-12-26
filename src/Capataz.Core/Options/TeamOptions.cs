using Capataz.Core.Contracts;

namespace Capataz.Core;

public sealed class TeamOptions
{
    /// <summary>Named teams; repositories may override them in .capataz.json.</summary>
    public Dictionary<string, TeamProfile> Profiles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tool allow and deny lists by member role. Denials take precedence.</summary>
    public Dictionary<string, ToolPolicy> ToolPolicies { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}
