using System.Reflection;
using Capataz.Core.Jobs;
using Capataz.Core.Workers;
using Capataz.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Capataz.Tests;

/// <summary>
/// A constructor default hides a missing registration: the class quietly runs without the dependency. So what the server
/// always registers is a required parameter.
/// </summary>
public sealed class ConstructorDependencyTests : IDisposable
{
    private readonly CapatazFactory _factory = new();

    public void Dispose() => _factory.Dispose();

    [Fact]
    public void A_registered_service_is_never_an_optional_constructor_parameter()
    {
        IServiceCollection? registered = null;
        using var host = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services => registered = services));
        host.CreateClient();
        var isService = host.Services.GetRequiredService<IServiceProviderIsService>();

        // The classes the container builds, factories included: what they really are once resolved.
        using var scope = host.Services.CreateScope();
        var built = registered!
            .Where(d => !d.IsKeyedService && !d.ServiceType.IsGenericTypeDefinition && d.ServiceType != typeof(CodexAppServerClient))
            .Where(d => d.ServiceType.Namespace?.StartsWith("Capataz", StringComparison.Ordinal) == true)
            .SelectMany(d => scope.ServiceProvider.GetServices(d.ServiceType))
            .Concat(scope.ServiceProvider.GetServices<IHostedService>())
            .Select(instance => instance!.GetType())
            .Where(t => t.Namespace?.StartsWith("Capataz", StringComparison.Ordinal) == true)
            .Distinct();

        var optional = built
            .SelectMany(t => t.GetConstructors().SelectMany(c => c.GetParameters()
                .Where(p => p.HasDefaultValue && isService.IsService(p.ParameterType))
                // Null unless CodexUseAppServer is on.
                .Where(p => p.ParameterType != typeof(CodexAppServerClient))
                .Select(p => $"{t.FullName}|{p.ParameterType.Name}|{p.Name}")))
            .Order()
            .ToList();

        Assert.True(optional.Count == 0, "Optional parameters of registered services:\n" + string.Join('\n', optional));
    }
}
