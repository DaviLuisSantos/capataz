using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Jobs;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public static class TeamProfileEndpoints
{
    public static IResult List(string? repoPath, IOptions<CapatazOptions> options, TeamProfileResolver resolver)
    {
        try
        {
            var repo = string.IsNullOrWhiteSpace(repoPath) ? null : RepoConfig.Load(repoPath);
            var names = options.Value.Team.Profiles.Keys.Concat((IEnumerable<string>?)repo?.Team?.Profiles.Keys ?? [])
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
            var lead = new Capataz.Core.Contracts.LeadSnapshot(options.Value.Lead.Provider, options.Value.Lead.Model, options.Value.Lead.Effort);
            return Results.Ok(new
            {
                Profiles = names.Select(name =>
                {
                    var profile = resolver.Resolve(name, lead, repo);
                    return new { profile.Name, profile.Mode, profile.Approval };
                }).ToArray(),
                options.Value.Swarm.SlashCommand,
            });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Results.BadRequest(new { error.Message });
        }
    }
}
