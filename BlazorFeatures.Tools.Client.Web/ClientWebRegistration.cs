using BlazorFeatures.Base;
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Client.Events.Channels;
using BlazorFeatures.Tools.Client.Operations;
using BlazorFeatures.Tools.Events;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BlazorFeatures.Tools.Client.Web;

public sealed class BlazorFeaturesToolsClientWebAssemblyMarker;

internal sealed class ClientWebRegistration : IFeatureRegistrationHandler
{
    public static void BeforeRegistration(FeatureRegistrationConfig config)
    {
        AddBrowserServices(config.Services);
        config.Services.Configure<EventClientOptions>(options => options.Origin = EventOrigin.WebAssembly);
    }

    public static void AfterRegistration(IServiceProvider services) { }

    internal static void AddBrowserServices(IServiceCollection services)
    {
        services.AddBlazorFeatureEvents();
        services.TryAddScoped<ILocalEventBridge, LocalEventBridge>();
        services.TryAddScoped<IEventChannel<LocalPageChannel>, LocalPageChannel>();

        services.AddDurableOperationClient();
        var fallback = services.FirstOrDefault(descriptor =>
            descriptor.ServiceType == typeof(IOperationCursorStore)
            && descriptor.ImplementationType == typeof(InMemoryOperationCursorStore));
        if (fallback is not null)
            services.Remove(fallback);

        services.TryAddScoped<IOperationCursorStore, BrowserOperationCursorStore>();
    }
}
