using Capataz.Core;
using Capataz.Core.Config;
using Capataz.Core.Fleet;
using Microsoft.Extensions.Options;

namespace Capataz.Server;

public static partial class ServiceCollectionExtensions
{
    /// <summary>Usage data of several installations in one. Comes after the statistics.</summary>
    private static void AddFleet(this IServiceCollection services)
    {
        services.AddSingleton(sp => InstallationIdentity.Load(
            sp.GetRequiredService<DataPaths>().Root, sp.GetRequiredService<IOptions<CapatazOptions>>().Value.Fleet.Name));
        services.AddSingleton(sp => new FleetToken(sp.GetRequiredService<DataPaths>().Root));
        services.AddSingleton(sp => new FleetStore(sp.GetRequiredService<DataPaths>().Root, sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<RepoFingerprint>();
        services.AddSingleton<FleetOutbox>();
        services.AddSingleton<FleetService>();
        services.AddSingleton<FleetSendService>();
    }
}
