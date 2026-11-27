using HangfireConfiguration = global::Hangfire.IGlobalConfiguration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BlazorFeatures.Tools.Hangfire;

public static class HangfireServiceCollectionExtensions
{
    public static IServiceCollection AddBlazorFeaturesHangfire(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<HangfireJobContext>();
        services.TryAddSingleton<IBackgroundJobContext>(serviceProvider =>
            serviceProvider.GetRequiredService<HangfireJobContext>());
        services.TryAddSingleton<IHangfireNativeJobContext>(serviceProvider =>
            serviceProvider.GetRequiredService<HangfireJobContext>());
        services.TryAddSingleton<BlazorFeaturesHangfireJobFilter>();
        services.TryAddSingleton<HangfireFilterRegistrationState>();

        return services;
    }

    public static HangfireConfiguration UseBlazorFeaturesHangfire(
        this HangfireConfiguration configuration,
        IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(services);

        var registrationState = services.GetRequiredService<HangfireFilterRegistrationState>();
        if (registrationState.TryRegister())
        {
            global::Hangfire.GlobalConfigurationExtensions.UseFilter(
                configuration,
                services.GetRequiredService<BlazorFeaturesHangfireJobFilter>());
        }

        return configuration;
    }

    internal sealed class HangfireFilterRegistrationState
    {
        private int _registered;

        internal bool TryRegister() => Interlocked.Exchange(ref _registered, 1) == 0;
    }
}
