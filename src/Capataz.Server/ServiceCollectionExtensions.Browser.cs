using Capataz.Core.Jobs;
using Capataz.Core.Verification;

namespace Capataz.Server;

public static partial class ServiceCollectionExtensions
{
    /// <summary>Browser checks.</summary>
    private static IServiceCollection AddBrowserChecks(this IServiceCollection services)
    {
        services.AddSingleton<BrowserCheckRunner>();
        services.AddSingleton<BrowserCheckStep>();
        return services;
    }
}
