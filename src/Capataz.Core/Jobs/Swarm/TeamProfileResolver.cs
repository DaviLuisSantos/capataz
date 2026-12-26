using Capataz.Core.Config;
using Capataz.Core.Contracts;
using Microsoft.Extensions.Options;

namespace Capataz.Core.Jobs;

/// <summary>Resolves repository overrides, the lead snapshot and effective role tool policies.</summary>
public sealed class TeamProfileResolver(IOptions<CapatazOptions> options)
{
    public TeamProfile Resolve(string profileName, LeadSnapshot lead, RepoConfig? repo)
    {
        var settings = options.Value;
        var global = Find(settings.Team.Profiles, profileName);
        var local = Find(repo?.Team?.Profiles, profileName);
        var profile = local is null ? global : global is null ? local : Merge(global, local);
        if (profile is null) throw new ArgumentException($"Unknown team profile '{profileName}'.", nameof(profileName));
        if (profile.Mode is not (TeamModes.Seed or TeamModes.Captain))
            throw new ArgumentException($"Unknown team mode '{profile.Mode}'.", nameof(profileName));
        if (profile.Approval is not (null or "automatic" or "staged"))
            throw new ArgumentException($"Unknown team approval '{profile.Approval}'.", nameof(profileName));
        var members = profile.Members ?? [];
        if (members.Count > settings.Swarm.MaxMembers || members.Select(m => m.Id).Distinct(StringComparer.Ordinal).Count() != members.Count
            || members.Any(m => string.IsNullOrWhiteSpace(m.Id) || m.Id == "captain" || string.IsNullOrWhiteSpace(m.Role)))
            throw new ArgumentException("Invalid team members or member limit exceeded.", nameof(profileName));

        return profile with
        {
            Name = profileName,
            Approval = profile.Approval ?? settings.Swarm.Approval,
            Members = members.Select(member =>
            {
                var policy = Find(repo?.Team?.ToolPolicies, member.Role) ?? Find(settings.Team.ToolPolicies, member.Role);
                var allowed = Intersect(member.AllowedTools, policy?.AllowedTools);
                var denied = (policy?.DeniedTools ?? []).Concat(member.DeniedTools ?? [])
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var depth = member.MaxDepth ?? settings.Swarm.MemberMaxDepth;
                if (depth < 0) throw new ArgumentException("Member depth cannot be negative.", nameof(profileName));
                return member with
                {
                    Worker = member.Worker ?? lead.Worker, Model = member.Model ?? lead.Model,
                    Effort = member.Effort ?? lead.Effort, Fallback = member.Fallback ?? lead.Fallback,
                    AllowedTools = allowed, DeniedTools = denied, MaxDepth = depth,
                };
            }).ToArray(),
        };
    }

    private static T? Find<T>(IReadOnlyDictionary<string, T>? dictionary, string key) where T : class =>
        dictionary?.FirstOrDefault(pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)).Value;

    private static IReadOnlyList<string>? Intersect(IReadOnlyList<string>? member, IReadOnlyList<string>? role) =>
        member is null ? role : role is null ? member : member.Intersect(role, StringComparer.OrdinalIgnoreCase).ToArray();

    private static TeamProfile Merge(TeamProfile global, TeamProfile local)
    {
        var members = (global.Members ?? []).ToDictionary(member => member.Id, StringComparer.Ordinal);
        foreach (var member in local.Members ?? [])
        {
            if (!members.TryGetValue(member.Id, out var inherited)) { members[member.Id] = member; continue; }
            members[member.Id] = member with
            {
                Role = string.IsNullOrWhiteSpace(member.Role) ? inherited.Role : member.Role,
                RolePrompt = member.RolePrompt ?? inherited.RolePrompt, Worker = member.Worker ?? inherited.Worker,
                Model = member.Model ?? inherited.Model, Effort = member.Effort ?? inherited.Effort,
                Fallback = member.Fallback ?? inherited.Fallback, AllowedTools = member.AllowedTools ?? inherited.AllowedTools,
                DeniedTools = member.DeniedTools ?? inherited.DeniedTools, MaxDepth = member.MaxDepth ?? inherited.MaxDepth,
            };
        }
        return local with
        {
            Mode = string.IsNullOrWhiteSpace(local.Mode) ? global.Mode : local.Mode,
            Approval = local.Approval ?? global.Approval, Members = members.Values.ToArray(),
            SeedTasks = local.SeedTasks ?? global.SeedTasks,
        };
    }
}
