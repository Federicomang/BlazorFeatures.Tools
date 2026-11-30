using BlazorFeatures.Base.Extensions;
using BlazorFeatures.Base.Server.Extensions;
using BlazorFeatures.Tools.Operations.Hangfire;
using BlazorFeatures.Tools.Server;
using BlazorFeatures.Tools.Server.Operations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace BlazorFeatures.Tools.Tests;

public sealed class DurableOperationDiscoveryTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void Hangfire_feature_registration_uses_default_or_overridden_connection(bool useOverride, bool runWorker)
    {
        const string connection = "Server=localhost;Database=hangfire;Integrated Security=true";
        var services = new ServiceCollection();
        services.AddFeatures(features =>
        {
            features.AddAssemblyContaining<HangfireDurableOperationStartupOptions>();
            features.AddAssemblyContaining<BlazorFeaturesToolsServerAssemblyMarker>();
            if (!useOverride)
                features.SetDefaultDb<Microsoft.EntityFrameworkCore.DbContext>(connection);

            features.OptionsConfigurator = options =>
            {
                if (options is not HangfireDurableOperationStartupOptions hangfire)
                    return;

                hangfire.Enabled = true;
                hangfire.RunWorker = runWorker;
                if (useOverride)
                    hangfire.ConnectionString = connection;
            };
        });

        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(HangfireOperationScheduler));
        Assert.Contains(services, descriptor => descriptor.ServiceType == typeof(global::Hangfire.IGlobalConfiguration));
        var hostedServices = services.Count(descriptor => descriptor.ServiceType == typeof(IHostedService));
        Assert.Equal(runWorker ? 2 : 1, hostedServices);
    }

    [Theory]
    [InlineData(null, "No default database connection string")]
    [InlineData("invalid", "connection string has an invalid format")]
    public void Enabled_hangfire_requires_a_valid_connection(string? connection, string expectedError)
    {
        var services = new ServiceCollection();
        var exception = Record.Exception(() => services.AddFeatures(features =>
        {
            features.AddAssemblyContaining<HangfireDurableOperationStartupOptions>();
            features.OptionsConfigurator = options =>
            {
                if (options is HangfireDurableOperationStartupOptions hangfire)
                {
                    hangfire.Enabled = true;
                    hangfire.ConnectionString = connection;
                }
            };
        }));

        var error = Assert.IsType<InvalidOperationException>(exception?.GetBaseException());
        Assert.Contains(expectedError, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Feature_registration_applies_package_options_to_durable_operations()
    {
        var services = new ServiceCollection();
        services.AddFeatures(features =>
        {
            features.AddAssemblyContaining<BlazorFeaturesToolsServerAssemblyMarker>();
            features.OptionsConfigurator = options =>
            {
                if (options is not DurableOperationServerOptions serverOptions)
                    return;

                serverOptions.RoutePrefix = "/api/background-operations";
                serverOptions.EventBatchSize = 100;
            };
        });

        using var provider = services.BuildServiceProvider();
        var serverOptions = provider.GetRequiredService<IOptions<DurableOperationServerOptions>>().Value;

        Assert.Equal("/api/background-operations", serverOptions.RoutePrefix);
        Assert.Equal(100, serverOptions.EventBatchSize);
        Assert.Equal(512, serverOptions.EventBufferCapacity);
    }

    [Fact]
    public void Feature_registration_discovers_operation_handlers_from_its_registry()
    {
        var services = new ServiceCollection();
        services.AddFeatures(features => features.AddAssemblies(
            typeof(DurableOperationDiscoveryTests).Assembly,
            typeof(BlazorFeaturesToolsServerAssemblyMarker).Assembly));

        var definition = Assert.Single(services
            .Where(descriptor => descriptor.ServiceType == typeof(DurableOperationDefinition))
            .Select(descriptor => descriptor.ImplementationInstance)
            .OfType<DurableOperationDefinition>());

        Assert.Equal("test.discovered", definition.OperationType);
        Assert.Equal(typeof(DiscoveredHandler), definition.HandlerType);
    }

    [Fact]
    public void Discovers_attributed_handler_and_its_contracts()
    {
        var services = new ServiceCollection();
        services.AddDurableOperations();
        services.AddSingleton<IOperationScheduler, DiscoveryScheduler>();
        services.AddDurableOperationsFromTypes([typeof(DiscoveredHandler)]);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });

        var definition = Assert.Single(provider.GetRequiredService<IDurableOperationRegistry>().Definitions);
        Assert.Equal("test.discovered", definition.OperationType);
        Assert.Equal(2, definition.Version);
        Assert.Equal("test-queue", definition.Queue);
        Assert.Equal(typeof(DiscoveryInput), definition.InputType);
        Assert.Equal(typeof(DiscoveryResult), definition.ResultType);

        using var scope = provider.CreateScope();
        Assert.IsType<DiscoveredHandler>(
            scope.ServiceProvider.GetRequiredService<IDurableOperationHandler<DiscoveryInput, DiscoveryResult>>());
        Assert.IsType<DiscoveredHandler>(
            scope.ServiceProvider.GetRequiredService<IDurableOperationCancellationHandler<DiscoveryInput>>());
    }

    [Fact]
    public void Rejects_duplicate_operation_types_during_discovery()
    {
        var services = new ServiceCollection();
        services.AddDurableOperations();

        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddDurableOperationsFromTypes([typeof(DiscoveredHandler), typeof(DiscoveredHandler)]));

        Assert.Contains("registered more than once", exception.Message, StringComparison.Ordinal);
    }

    public sealed record DiscoveryInput(string Value);
    public sealed record DiscoveryResult(string Value);

    [DurableOperation("test.discovered", Version = 2, Queue = "test-queue")]
    public sealed class DiscoveredHandler :
        IDurableOperationHandler<DiscoveryInput, DiscoveryResult>,
        IDurableOperationCancellationHandler<DiscoveryInput>
    {
        public Task<DiscoveryResult> ExecuteAsync(
            DiscoveryInput input,
            IDurableOperationContext context,
            CancellationToken cancellationToken)
            => Task.FromResult(new DiscoveryResult(input.Value));

        public Task CancelExternalAsync(
            DiscoveryInput input,
            IDurableOperationContext context,
            CancellationToken cancellationToken)
            => Task.CompletedTask;
    }

    private sealed class DiscoveryScheduler : IOperationScheduler
    {
        public string Name => "test";

        public Task<string> ScheduleAsync(
            Guid operationId,
            string queue,
            CancellationToken cancellationToken = default)
            => Task.FromResult(operationId.ToString("N"));

        public Task RequestCancellationAsync(
            string schedulerJobId,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
