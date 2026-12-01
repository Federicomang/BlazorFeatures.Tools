using BlazorFeatures.Base;
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Client.Operations;
using BlazorFeatures.Tools.Client.Web;
using BlazorFeatures.Tools.Server.Events;
using BlazorFeatures.Tools.Server.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BlazorFeatures.Tools.Server.Web;

public sealed class BlazorFeaturesToolsServerWebAssemblyMarker;

internal sealed class ServerWebRegistration : IFeatureRegistrationHandler
{
    public static void BeforeRegistration(FeatureRegistrationConfig config)
    {
        var services = config.Services;
        ClientWebRegistration.AddBrowserServices(services);
        services.AddScoped<ServerEventManager>();
        services.Replace(ServiceDescriptor.Scoped<IEventManager>(provider =>
            provider.GetRequiredService<ServerEventManager>()));
        services.AddScoped<ServerDurableOperationManager>();
        services.Replace(ServiceDescriptor.Scoped<IDurableOperationManager>(provider =>
            provider.GetRequiredService<ServerDurableOperationManager>()));
    }

    public static void AfterRegistration(IServiceProvider services) { }
}
