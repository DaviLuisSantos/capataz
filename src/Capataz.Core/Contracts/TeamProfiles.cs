namespace Capataz.Core.Contracts;

public static class TeamModes
{
    public const string Seed = "seed";
    public const string Captain = "captain";
}

public sealed record LeadSnapshot(string Worker, string? Model = null, string? Effort = null, string? Fallback = null);

public sealed record ToolPolicy(IReadOnlyList<string>? AllowedTools = null, IReadOnlyList<string>? DeniedTools = null)
{
    public bool Allows(string tool) =>
        DeniedTools?.Contains(tool, StringComparer.OrdinalIgnoreCase) != true
        && (AllowedTools is null || AllowedTools.Contains(tool, StringComparer.OrdinalIgnoreCase));
}

public sealed record TeamMemberSpec(string Id, string Role, string? RolePrompt = null, string? Worker = null,
    string? Model = null, string? Effort = null, string? Fallback = null,
    IReadOnlyList<string>? AllowedTools = null, IReadOnlyList<string>? DeniedTools = null, int? MaxDepth = null);

public sealed record TeamProfile(string Name, string Mode, string? Approval = null,
    IReadOnlyList<TeamMemberSpec>? Members = null, IReadOnlyList<CallerSubtaskRequest>? SeedTasks = null,
    bool QualityGates = false);
