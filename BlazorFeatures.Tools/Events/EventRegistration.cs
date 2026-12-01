using BlazorFeatures.Base;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BlazorFeatures.Tools.Client.Events;

public static class EventServiceCollectionExtensions
{
    public static IServiceCollection AddBlazorFeatureEvents(this IServiceCollection services)
    {
        services.AddOptions<EventClientOptions>();
        services.TryAddSingleton<IEventDescriptorRegistry, EventDescriptorRegistry>();
        services.TryAddScoped<EventDispatcher>();
        services.TryAddScoped<IEventDispatcher>(provider => provider.GetRequiredService<EventDispatcher>());
        services.TryAddScoped<EventManager>();
        services.TryAddScoped<IEventManager>(provider => provider.GetRequiredService<EventManager>());
        return services;
    }

    public static IServiceCollection AddEventChannel<TChannel, TImplementation>(this IServiceCollection services)
        where TChannel : class, IEventChannelContract
        where TImplementation : class, IEventChannel<TChannel>
    {
        services.AddScoped<TImplementation>();
        services.AddScoped<IEventChannel<TChannel>>(provider => provider.GetRequiredService<TImplementation>());
        return services;
    }
}

public sealed class EventClientOptions
{
    public EventOrigin Origin { get; set; } = EventOrigin.Client;
}

public sealed class ClientEventRegistration : IFeatureRegistrationHandler
{
    public static void BeforeRegistration(FeatureRegistrationConfig config)
        => config.Services.AddBlazorFeatureEvents();

    public static void AfterRegistration(IServiceProvider services)
    {
    }
}
