using Capataz.Core.Jobs;

namespace Capataz.Server;

public static partial class ServiceCollectionExtensions
{
    /// <summary>Repository hooks.</summary>
    private static IServiceCollection AddHooks(this IServiceCollection services)
    {
        services.AddSingleton<HookRunner>();
        services.AddHostedService<HookEventService>();
        return services;
    }
}
