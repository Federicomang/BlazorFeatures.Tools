using BlazorFeatures.Abstractions.Enums;
using BlazorFeatures.Abstractions.Options;
using BlazorFeatures.Base;
using BlazorFeatures.Base.Attributes;
using BlazorFeatures.Base.Server.Extensions;
using BlazorFeatures.Tools.Hangfire;
using Hangfire;
using Hangfire.SqlServer;
using Microsoft.Data.SqlClient;

[assembly: FeatureAssembly(RenderType.Server)]

namespace BlazorFeatures.Tools.Operations.Hangfire;

public sealed class HangfireDurableOperationStartupOptions : IFeatureOptions
{
    public bool Enabled { get; set; }

    public string? ConnectionString { get; set; }

    public bool RunWorker { get; set; }

    public string[] Queues { get; set; } = ["default", "operations"];
}

public sealed class HangfireDurableOperationRegistration : IFeatureRegistrationHandler
{
    public static void BeforeRegistration(FeatureRegistrationConfig config)
    {
        if (config.GetOptionsOf<HangfireDurableOperationStartupOptions>() is not
            HangfireDurableOperationStartupOptions { Enabled: true } options)
        {
            return;
        }

        var connectionString = options.ConnectionString ?? config.GetDefaultDbConnectionString();
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("The Hangfire SQL Server connection string must not be empty.");

        try
        {
            _ = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            throw new InvalidOperationException("The Hangfire SQL Server connection string has an invalid format.");
        }

        config.Services.AddHangfireDurableOperations();
        config.Services.AddHangfire((services, hangfire) => hangfire
            .UseBlazorFeaturesHangfire(services)
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UseSqlServerStorage(connectionString, new SqlServerStorageOptions
            {
                SqlClientFactory = SqlClientFactory.Instance
            }));

        if (options.RunWorker)
            config.Services.AddHangfireServer(server => server.Queues = options.Queues);
    }

    public static void AfterRegistration(IServiceProvider services) { }
}
