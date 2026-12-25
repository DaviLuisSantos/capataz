using Capataz.Core.Git;
using Capataz.Core.Jobs;

namespace Capataz.Server;

public static partial class ServiceCollectionExtensions
{
    /// <summary>The GitHub loop.</summary>
    private static IServiceCollection AddGitHubLoop(this IServiceCollection services)
    {
        services.AddSingleton<PullRequestClient>();
        services.AddSingleton<PullRequestService>();
        services.AddSingleton<IPrWatchGitHub, PrWatchGitHub>();
        services.AddSingleton<IPrWatchJobs, PrWatchJobs>();
        services.AddSingleton<PrWatcher>();
        services.AddHostedService<PrWatchHostedService>();
        return services;
    }
}
