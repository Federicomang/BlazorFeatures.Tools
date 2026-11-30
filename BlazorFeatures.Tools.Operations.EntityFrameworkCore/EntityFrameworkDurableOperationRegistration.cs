using BlazorFeatures.Abstractions.Enums;
using BlazorFeatures.Abstractions.Options;
using BlazorFeatures.Base;
using BlazorFeatures.Base.Attributes;
using BlazorFeatures.Base.Server.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

[assembly: FeatureAssembly(RenderType.Server)]

namespace BlazorFeatures.Tools.Operations.EntityFrameworkCore;

public sealed class EntityFrameworkDurableOperationStartupOptions : IFeatureOptions
{
    public bool Enabled { get; set; }

    public Type? DbContextType { get; set; }
}

public sealed class EntityFrameworkDurableOperationRegistration : IFeatureRegistrationHandler
{
    public static void BeforeRegistration(FeatureRegistrationConfig config)
    {
        if (config.GetOptionsOf<EntityFrameworkDurableOperationStartupOptions>() is not
            EntityFrameworkDurableOperationStartupOptions { Enabled: true } options)
        {
            return;
        }

        var contextType = options.DbContextType ?? config.GetDefaultDbContextType();
        if (!typeof(DbContext).IsAssignableFrom(contextType) || contextType.IsAbstract || contextType.ContainsGenericParameters)
        {
            throw new InvalidOperationException(
                $"The EF durable operation store requires a concrete DbContext type. Received '{contextType}'.");
        }

        var factoryType = typeof(IDbContextFactory<>).MakeGenericType(contextType);
        if (!config.Services.Any(descriptor => descriptor.ServiceType == factoryType && !descriptor.IsKeyedService))
        {
            throw new InvalidOperationException(
                $"The EF durable operation store requires {factoryType}. Register it before AddFeatures().");
        }

        config.Services.AddEntityFrameworkDurableOperations(contextType, ServiceLifetime.Scoped);
    }

    public static void AfterRegistration(IServiceProvider services) { }
}
