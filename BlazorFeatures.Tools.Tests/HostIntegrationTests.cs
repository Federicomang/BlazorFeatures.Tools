using BlazorFeatures.Base;
using BlazorFeatures.Base.Shared.Web;
using BlazorFeatures.Tools.Client;
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Client.Events.Channels;
using BlazorFeatures.Tools.Client.Operations;
using BlazorFeatures.Tools.Client.Web;
using BlazorFeatures.Tools.Server;
using BlazorFeatures.Tools.Server.Events;
using BlazorFeatures.Tools.Server.Operations;
using BlazorFeatures.Tools.Server.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using System.Security.Claims;
using Xunit;
using ClientFeatures = BlazorFeatures.Base.Client.Extensions.ServiceExtensions;
using ClientWebFeatures = BlazorFeatures.Base.Client.Web.Extensions.ServiceExtensions;
using ServerFeatures = BlazorFeatures.Base.Server.Extensions.ServiceExtensions;
using ServerWebFeatures = BlazorFeatures.Base.Server.Web.Extensions.ServiceExtensions;

namespace BlazorFeatures.Tools.Tests;

public sealed class HostIntegrationTests
{
    [Fact]
    public async Task Native_client_receives_events_from_a_headless_server()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IOperationScheduler, UnusedScheduler>();
        ServerFeatures.AddFeatures(builder.Services, config =>
        {
            config.ScanLoadedAssemblies = false;
            config.AddAssemblyContaining<BlazorFeaturesToolsServerAssemblyMarker>();
            config.AddAssemblyContaining<SampleEventFeature>();
        });
        builder.Services.AddSignalREventChannel<AllowedChannel, TestServerChannel>();
        await using var app = builder.Build();
        app.Use((context, next) =>
        {
            context.User = new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "integration-test")], "Tests"));
            return next(context);
        });
        app.MapSignalREventHub<TestEventHub, AllowedChannel>("/events");
        app.MapDurableOperationEndpoints();
        await app.StartAsync(cancellationToken);

        await using var backend = app.Services.CreateAsyncScope();
        Assert.NotNull(backend.ServiceProvider.GetRequiredService<IServerEventPublisher>());
        Assert.Null(backend.ServiceProvider.GetService<AuthenticationStateProvider>());
        Assert.Null(backend.ServiceProvider.GetService<IJSRuntime>());
        Assert.Null(backend.ServiceProvider.GetService<FeatureRootComponentsManager>());

        var services = new ServiceCollection();
        ClientFeatures.AddFeatures(services, config =>
        {
            config.ScanLoadedAssemblies = false;
            config.AddAssemblyContaining<BlazorFeaturesToolsClientAssemblyMarker>();
            config.AddAssemblyContaining<SampleEventFeature>();
        });
        services.AddSingleton(new HttpClient { BaseAddress = new Uri(app.Urls.Single()) });
        services.AddSingleton(new TestHubAddress(new Uri(new Uri(app.Urls.Single()), "/events")));
        services.AddEventChannel<AllowedChannel, TestNativeChannel>();
        await using var provider = services.BuildServiceProvider();
        await using var client = provider.CreateAsyncScope();
        Assert.Null(client.ServiceProvider.GetService<IJSRuntime>());
        Assert.Null(client.ServiceProvider.GetService<FeatureRootComponentsManager>());
        Assert.NotNull(client.ServiceProvider.GetRequiredService<IDurableOperationManager>());
        var operations = await client.ServiceProvider.GetRequiredService<IDurableOperationManager>()
            .ListAsync(cancellationToken: cancellationToken);
        Assert.Empty(operations.Items);
        var events = client.ServiceProvider.GetRequiredService<IEventManager>();
        var received = new TaskCompletionSource<(int Value, EventOrigin Origin)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = EventChannelScope.Create("site", "42");
        await using var subscription = await events.SubscribeAsync<AllowedChannel, SampleEvent>(
            scope,
            (message, context, _) =>
            {
                received.TrySetResult((message.Value, context.Origin));
                return ValueTask.CompletedTask;
            },
            cancellationToken);
        var response = await events.PublishAsync<AllowedChannel, SampleEvent>(
            scope, new SampleEvent { Value = 42 }, cancellationToken);
        Assert.True(response.Success, string.Join("; ", response.Messages));
        Assert.True(response.Data?.RemoteBroadcastAccepted);
        Assert.Equal((42, EventOrigin.SignalR), await received.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Web_hosts_discover_only_the_matching_root_and_use_web_services(bool isClient)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IJSRuntime, UnusedJsRuntime>();
        services.AddScoped<AuthenticationStateProvider, TestAuthenticationStateProvider>();
        services.AddSingleton<IOperationScheduler, UnusedScheduler>();
        services.AddSingleton(new HttpClient());
        var rootAssembly = isClient
            ? typeof(BlazorFeaturesToolsClientWebAssemblyMarker).Assembly
            : typeof(BlazorFeaturesToolsServerWebAssemblyMarker).Assembly;
        if (isClient)
            ClientWebFeatures.AddFeatures(services, ConfigureAssemblies);
        else
            ServerWebFeatures.AddFeatures(services, ConfigureAssemblies);

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var root = Assert.Single(provider.GetRequiredService<FeatureRootComponentsManager>().RootComponents);
        Assert.Equal(rootAssembly, root.Assembly);
        Assert.Equal("BrowserOperationCursorStore", scope.ServiceProvider
            .GetRequiredService<IOperationCursorStore>().GetType().Name);
        Assert.Equal(isClient ? nameof(EventManager) : "ServerEventManager",
            scope.ServiceProvider.GetRequiredService<IEventManager>().GetType().Name);
        Assert.Equal(isClient ? "HttpDurableOperationManager" : "ServerDurableOperationManager",
            scope.ServiceProvider.GetRequiredService<IDurableOperationManager>().GetType().Name);
    }

    private static void ConfigureAssemblies(FeatureConfigBuilder config)
    {
        config.ScanLoadedAssemblies = false;
        config.AddAssemblyContaining<BlazorFeaturesToolsClientAssemblyMarker>();
        config.AddAssemblyContaining<BlazorFeaturesToolsClientWebAssemblyMarker>();
        config.AddAssemblyContaining<BlazorFeaturesToolsServerAssemblyMarker>();
        config.AddAssemblyContaining<BlazorFeaturesToolsServerWebAssemblyMarker>();
    }

    public sealed record TestHubAddress(Uri Url);

    public sealed class TestNativeChannel(IEventDispatcher dispatcher, TestHubAddress address)
        : NativeSignalREventChannel<AllowedChannel>(dispatcher)
    {
        public override string Name => AllowedTestChannel.ChannelName;
        protected override HubConnection CreateConnection() => new HubConnectionBuilder().WithUrl(address.Url).Build();
    }

    public sealed class TestEventHub(
        IEventChannel<AllowedChannel> channel, IEventCoordinator coordinator, IOptions<EventServerOptions> options)
        : EventHub<AllowedChannel>(channel, coordinator, options);

    public sealed class TestServerChannel(
        IServerEventRouter router, IHubContext<TestEventHub> hub, IOptions<EventServerOptions> options)
        : SignalREventChannel<AllowedChannel, TestEventHub>(router, hub, options)
    {
        public override string Name => AllowedTestChannel.ChannelName;

        public override ValueTask<EventAuthorizationResult> AuthorizeJoinAsync(
            EventAuthorizationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(EventAuthorizationResult.Allow());

        public override ValueTask<EventAuthorizationResult> AuthorizePublishAsync(
            IEventRequest eventRequest, EventAuthorizationContext context, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(EventAuthorizationResult.Allow());
    }

    private sealed class TestAuthenticationStateProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync()
            => Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity())));
    }

    private sealed class UnusedJsRuntime : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotSupportedException();

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => throw new NotSupportedException();
    }

    private sealed class UnusedScheduler : IOperationScheduler
    {
        public string Name => "integration-test";

        public Task<string> ScheduleAsync(Guid operationId, string queue, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task RequestCancellationAsync(string schedulerJobId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
