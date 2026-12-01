# BlazorFeatures.Tools

Reusable integrations and typed, authorized events for BlazorFeatures applications.

## Packages

| Package | Purpose |
|---|---|
| `BlazorFeatures.Tools.Abstractions` | Stable wire contracts for shared projects and external .NET clients |
| `BlazorFeatures.Tools.Client` | `IEventManager`, native .NET SignalR transport, and HTTP/SSE durable operations |
| `BlazorFeatures.Tools.Client.Web` | WebAssembly root component, browser event bridge, JavaScript SignalR, and browser cursors |
| `BlazorFeatures.Tools.Server` | Event pipeline, SignalR hubs, and durable operation services and endpoints |
| `BlazorFeatures.Tools.Server.Web` | Interactive Server root component and direct circuit event and durable operation managers |
| `BlazorFeatures.Tools.Hangfire` | Reusable background-job context and Hangfire filters; no storage or server ownership |
| `BlazorFeatures.Tools.Operations.EntityFrameworkCore` | Durable operation and ordered event-journal persistence |
| `BlazorFeatures.Tools.Operations.Hangfire` | Hangfire scheduler adapter for durable operations |

All packages target .NET 10 and .NET 11. Tools 3.0 uses BlazorFeatures Base 3.0.
`BlazorFeatures.Tools.Hangfire` is independent from the feature runtime.

### Upgrade a Blazor application

- In WebAssembly, use `BlazorFeatures.Tools.Client.Web` and the
  `BlazorFeatures.Base.Client.Web.Extensions` startup extensions.
- In Interactive Server, use `BlazorFeatures.Tools.Server.Web` and register features
  with `BlazorFeatures.Base.Server.Web.Extensions.ServiceExtensions.AddFeatures`.
  The `app.UseFeatures()` extension is in `BlazorFeatures.Base.Server.Extensions`.
- Add the matching Tools Web assembly marker to feature discovery, alongside the
  Tools client or server marker. The root components are discovered from those
  Web assemblies. The browser assets are served under
  `_content/BlazorFeatures.Tools.Client.Web/`.

The event and operation APIs, browser channel types, hub routes, and wire contracts
keep their existing usage. API-only hosts use `BlazorFeatures.Tools.Server` and the
`BlazorFeatures.Base.Server.Extensions` startup extensions. They can map the same
SignalR and durable operation endpoints without installing the Web packages.

## Hangfire integration

`BlazorFeatures.Tools.Hangfire` is storage-neutral and never starts a Hangfire server.
Register its context and attach its DI-resolved filter while configuring Hangfire:

```csharp
builder.Services.AddBlazorFeaturesHangfire();

builder.Services.AddHangfire((serviceProvider, configuration) => configuration
    .UseBlazorFeaturesHangfire(serviceProvider)
    .UseSqlServerStorage(connectionString));
```

The host independently decides whether it should process jobs:

```csharp
builder.Services.AddHangfireServer(options =>
{
    options.Queues = ["operations", "default"];
});
```

An API-only process can omit `AddHangfireServer`; a separate worker can register the
same integration and own the processing server. The package does not depend on
`Hangfire.SqlServer`, choose a storage provider in the host.

## Durable operations

Durable operations model long-running, observable and cancellable application work.
One operation maps to one runner job; individual progress or streaming events are
buffered and written to an ordered database journal, not converted into Hangfire jobs.

Define an operation handler in a server Feature assembly. The handler is discovered
automatically from the same assembly catalog used by BlazorFeatures:

```csharp
public sealed record ExportInput(Guid CustomerId);
public sealed record ExportResult(Guid ArtifactId);

[DurableOperation("report.export", Version = 1, Queue = "operations")]
public sealed class ExportHandler :
    IDurableOperationHandler<ExportInput, ExportResult>
{
    public async Task<ExportResult> ExecuteAsync(
        ExportInput input,
        IDurableOperationContext context,
        CancellationToken cancellationToken)
    {
        await context.ReportProgressAsync(10, "Loading data", cancellationToken);
        // Perform work and publish domain-specific events as needed.
        await context.PublishAsync(
            "export.page-created",
            new { page = 1 },
            cancellationToken);
        return new ExportResult(Guid.NewGuid());
    }
}
```

Register the server services. No per-handler registration is required:

```csharp
builder.Services.AddDurableOperations(options =>
{
    options.RoutePrefix = "/api/operations";
    options.EventBufferCapacity = 512;
    options.EventBatchSize = 50;
});
```

The handler assembly must be included in `AddFeatures`/`AddSharedServices`. Input and
result types are inferred from `IDurableOperationHandler<TInput, TResult>`; the attribute
supplies the stable protocol name, version and Hangfire queue. Explicit registration via
`AddDurableOperation<THandler, TInput, TResult>` remains available for handlers that do
not use discovery.

### Entity Framework Core persistence

Use a dedicated or application `DbContext`. The context must apply the operation model
and be registered through `IDbContextFactory<TContext>` so long-running operations never
hold a scoped context or SQL connection while waiting on external streams:

```csharp
public sealed class OperationsDbContext(DbContextOptions<OperationsDbContext> options)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.AddDurableOperations("operations");
}

builder.Services.AddDbContextFactory<OperationsDbContext>(options =>
    options.UseSqlServer(connectionString));
builder.Services.AddEntityFrameworkDurableOperations<OperationsDbContext>();
```

Create and apply an EF migration from the host project after adding the model.

### Hangfire scheduling

The Hangfire adapter schedules only the operation ID. Input, status, checkpoints and
results remain in the durable store:

```csharp
builder.Services.AddBlazorFeaturesHangfire();
builder.Services.AddHangfireDurableOperations();
builder.Services.AddHangfire((serviceProvider, configuration) => configuration
    .UseBlazorFeaturesHangfire(serviceProvider)
    .UseSqlServerStorage(connectionString));
builder.Services.AddHangfireServer(options =>
{
    options.Queues = ["operations", "default"];
});
```

Hangfire automatic retries are disabled for the wrapper job because operation failure is
recorded in the domain state. `POST /{id}/retry` creates a new auditable operation attempt.

### Registering the adapters with AddFeatures

Register the host's `IDbContextFactory<TContext>` before `AddFeatures`. Then add the adapter
assemblies and enable the adapters in the server's feature configuration.

```csharp
builder.Services.AddFeatures(features =>
{
    features.SetDefaultDb<ApplicationDbContext>(connectionString);
    features.AddAssemblyContaining<BlazorFeaturesToolsServerAssemblyMarker>();
    features.AddAssemblyContaining<EntityFrameworkDurableOperationStartupOptions>();
    features.AddAssemblyContaining<HangfireDurableOperationStartupOptions>();
    features.OptionsConfigurator = options =>
    {
        switch (options)
        {
            case EntityFrameworkDurableOperationStartupOptions ef:
                ef.Enabled = true;
                break;
            case HangfireDurableOperationStartupOptions hangfire:
                hangfire.Enabled = true;
                hangfire.RunWorker = true;
                break;
        }
    };
});
```

Set `DbContextType` to select another registered context factory. EF uses the connection
configured on that context. Set `ConnectionString` on the Hangfire options to use a
separate SQL Server database. An API-only host can leave `RunWorker` disabled.

### Endpoints

Map and protect the endpoint group in the host:

```csharp
app.MapDurableOperationEndpoints().RequireAuthorization();
```

| Method | Route | Purpose |
|---|---|---|
| `POST` | `/api/operations/{operationType}` | Create and schedule an operation; supports `Idempotency-Key` |
| `GET` | `/api/operations/{id}` | Read status, progress and links |
| `GET` | `/api/operations?active=true` | List the current user's operations |
| `GET` | `/api/operations/{id}/events` | Read a page of durable events after a cursor |
| `GET` | `/api/operations/{id}/stream` | Replay and tail events as SSE using `Last-Event-ID` |
| `POST` | `/api/operations/{id}/cancel` | Request cooperative cancellation |
| `POST` | `/api/operations/{id}/retry` | Create a new attempt from a failed/cancelled operation |
| `GET` | `/api/operations/{id}/result` | Read the successful JSON result |

The default authorization service requires an authenticated owner. Replace
`IOperationAuthorizationService` to implement tenant, role or operation-specific rules.

### Client and render modes

`IDurableOperationManager` is the common client API. In WebAssembly and native .NET
clients it uses HTTP and an SSE connection. In Interactive Server it replays the database journal and waits on the
in-process notifier, without opening an HTTP connection back to the same host.

```csharp
var operation = await operations.StartAsync<ExportInput>(
    "report.export",
    new(customerId),
    idempotencyKey: requestId);

subscription = await operations.SubscribeAsync(
    operation.Id,
    async (operationEvent, cancellationToken) =>
    {
        // Apply the event to component state through InvokeAsync when required.
        await ValueTask.CompletedTask;
    });
```

The browser cursor is stored in `sessionStorage` and advanced only after the application
handler completes. Reloading the page therefore resumes from the last processed event.
Native clients use an in-memory cursor per DI scope by default. Register your own
`IOperationCursorStore` to resume after restarting the application.
The server remains authoritative: clients should also call `ListAsync(activeOnly: true)`
to rediscover active operations after a reload.

For upstream resumable streams, persist the provider cursor atomically with the event:

```csharp
await context.PublishAndSaveCheckpointAsync(
    "provider.chunk",
    chunk,
    new ProviderCheckpoint(providerEventId),
    cancellationToken);
```

The EF provider commits the journal rows and checkpoint in the same transaction. Event
writers use a bounded channel and batched short-lived contexts, providing backpressure
without keeping SQL connections open for the lifetime of the operation or SSE client.

## Delivery model

`IEventManager` is the single application API. Its implementation depends on the runtime:

```text
LocalPageChannel
  component -> .NET dispatcher -> JavaScript bridge -> another renderer in the same document

WebAssembly distributed channel
  component -> JavaScript SignalR client -> Hub -> event feature -> server circuits + SignalR group

Interactive Server distributed channel
  component -> event feature in-process -> server circuits + SignalR group
```

Interactive Server never opens a second application SignalR connection. Its subscriptions are registered directly in `IServerEventRouter`. The existing Blazor circuit is only used by Blazor to render the resulting UI changes.

Delivery is best-effort. A successful remote broadcast means that SignalR accepted the send, not that every remote handler completed. Persist critical commands before publishing them.

`EventResponse.InProcessDeliveriesAccepted` counts local handlers or server-circuit queues that accepted the event; it is not an end-to-end acknowledgement from remote clients.

## Define a channel and event

Place contracts in the client/shared project:

```csharp
using BlazorFeatures.Tools.Events;

public sealed class FactoryChannel : IEventChannelContract
{
}

[EventName("factory.machine-telemetry", version: 1)]
public sealed record MachineTelemetryReported(
    string DeviceId,
    decimal Temperature,
    DateTimeOffset MeasuredAtUtc)
    : IEventRequest,
      IEventFor<FactoryChannel>;
```

`EventName` is the stable wire identity. Do not use CLR type names as protocol names. `IEventFor<TChannel>` is an allowlist checked both at compile time and for untrusted Hub messages.

Every event must be discoverable as a BlazorFeatures feature. A client feature can inherit the safe default implementation:

```csharp
using BlazorFeatures.Tools.Client.Events;

public class MachineTelemetryFeature
    : EventFeature<MachineTelemetryReported>
{
}
```

The default implementation denies server execution. The server project supplies the real implementation:

```csharp
using BlazorFeatures.Abstractions;
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Events;

public sealed class MachineTelemetryServerFeature(
    ITelemetryRepository telemetry)
    : MachineTelemetryFeature
{
    public override ValueTask<EventAuthorizationResult> AuthorizeEventAsync(
        MachineTelemetryReported request,
        EventAuthorizationContext context,
        CancellationToken cancellationToken = default)
    {
        var deviceId = context.User.FindFirst("device_id")?.Value;
        return ValueTask.FromResult(deviceId == request.DeviceId
            ? EventAuthorizationResult.Allow()
            : EventAuthorizationResult.Deny("The device identity does not match the payload."));
    }

    public override async Task<FeatureResponse<EventResponse>> HandleServer(
        MachineTelemetryReported request,
        IFeatureContext featureContext,
        CancellationToken cancellationToken = default)
    {
        await telemetry.StoreAsync(request, cancellationToken);
        return FeatureResponse<EventResponse>.AsSuccess(new());
    }
}
```

`AuthorizeEventAsync` and `HandleServer` run on the same feature instance and in the same DI scope. The event is distributed only after `HandleServer` succeeds.

## Implement the browser channel

```csharp
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Client.Events.Channels;
using Microsoft.JSInterop;

public sealed class FactoryBrowserChannel(
    IJSRuntime jsRuntime,
    IEventDispatcher dispatcher)
    : SignalREventChannel<FactoryChannel>(jsRuntime, dispatcher)
{
    public override string Name => "factory";

    public override string HubUrl => "/hubs/events/factory";

    // Override GetAccessTokenAsync when the app uses bearer authentication.
    // Same-origin cookie authentication needs no override.
}
```

The official Microsoft SignalR 10.0.11 browser client is included in the RCL and loaded lazily. A connection is opened only when the channel is first published to or subscribed to. Active scopes are rejoined after reconnection.

## Implement the server channel and Hub

```csharp
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Server.Events;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Options;

public sealed class FactoryServerChannel(
    IServerEventRouter router,
    IHubContext<FactoryHub> hubContext,
    IOptions<EventServerOptions> options,
    IPlantAuthorization authorization)
    : SignalREventChannel<FactoryChannel, FactoryHub>(
        router,
        hubContext,
        options)
{
    public override string Name => "factory";

    public override async ValueTask<EventAuthorizationResult> AuthorizeJoinAsync(
        EventAuthorizationContext context,
        CancellationToken cancellationToken = default)
        => await authorization.CanReadAsync(context.User, context.Scope, cancellationToken)
            ? EventAuthorizationResult.Allow()
            : EventAuthorizationResult.Deny();

    public override async ValueTask<EventAuthorizationResult> AuthorizePublishAsync(
        IEventRequest eventRequest,
        EventAuthorizationContext context,
        CancellationToken cancellationToken = default)
        => await authorization.CanPublishAsync(context.User, context.Scope, cancellationToken)
            ? EventAuthorizationResult.Allow()
            : EventAuthorizationResult.Deny();
}

public sealed class FactoryHub(
    IEventChannel<FactoryChannel> channel,
    IEventCoordinator coordinator,
    IOptions<EventServerOptions> options)
    : EventHub<FactoryChannel>(channel, coordinator, options)
{
}
```

The Hub has no business logic. It delegates join authorization to the channel and publication to the event coordinator.

## Register the host

Client project:

```csharp
using BlazorFeatures.Base.Client.Web.Extensions;
using BlazorFeatures.Tools.Client;
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Client.Web;

builder.Services.AddFeatures(config =>
{
    config.AddAssemblyContaining<MyClientAssemblyMarker>();
    config.AddAssemblyContaining<BlazorFeaturesToolsClientAssemblyMarker>();
    config.AddAssemblyContaining<BlazorFeaturesToolsClientWebAssemblyMarker>();
});

builder.Services.AddEventChannel<FactoryChannel, FactoryBrowserChannel>();
```

Server project:

```csharp
using BlazorFeatures.Tools.Server;
using BlazorFeatures.Tools.Server.Web;

BlazorFeatures.Base.Server.Web.Extensions.ServiceExtensions.AddFeatures(builder.Services, config =>
{
    config.AddAssemblyContaining<MyClientAssemblyMarker>();
    config.AddAssemblyContaining<MyServerAssemblyMarker>();
    config.AddAssemblyContaining<BlazorFeaturesToolsServerAssemblyMarker>();
    config.AddAssemblyContaining<BlazorFeaturesToolsServerWebAssemblyMarker>();
});

builder.Services.AddSignalREventChannel<FactoryChannel, FactoryServerChannel>();

builder.Services.ConfigureBlazorFeatureEvents(options =>
{
    options.MaximumPayloadBytes = 64 * 1024;
    options.MaximumScopesPerConnection = 32;
    options.ServerSubscriberQueueCapacity = 256;
    options.DuplicateRetention = TimeSpan.FromMinutes(10);
    options.MaximumDeduplicationEntries = 100_000;
});
```

Map the Hub and apply an application policy:

```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("FactoryEvents", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireClaim("scope", "factory.events");
    });
});

app.MapSignalREventHub<FactoryHub, FactoryChannel>(
        "/hubs/events/factory")
    .RequireAuthorization("FactoryEvents");
```

Use `.RequireAuthorization()` when authentication alone is sufficient. Omit endpoint authorization only for a deliberately public channel; channel authorization still runs for every join and publish.

The binding registry enforces one channel to one Hub and rejects duplicate Hub routes.

## Publish and subscribe

Use a scope to isolate a tenant, room, plant, document, or device:

```csharp
var plantScope = EventChannelScope.Create("plant", plantId.ToString());

var response = await eventManager.PublishAsync<
    FactoryChannel,
    MachineTelemetryReported>(
        plantScope,
        new MachineTelemetryReported(
            "machine-17",
            72.5m,
            DateTimeOffset.UtcNow),
        cancellationToken);
```

Subscribe from a component and dispose the lease:

```csharp
private IAsyncDisposable? subscription;

protected override async Task OnInitializedAsync()
{
    subscription = await eventManager.SubscribeAsync<
        FactoryChannel,
        MachineTelemetryReported>(
            EventChannelScope.Create("plant", PlantId.ToString()),
            async (message, delivery, cancellationToken) =>
            {
                await InvokeAsync(() =>
                {
                    temperature = message.Temperature;
                    StateHasChanged();
                });
            });
}

public async ValueTask DisposeAsync()
{
    if (subscription is not null)
        await subscription.DisposeAsync();
}
```

Use `InvokeAsync` before changing component state because server events can be delivered outside the renderer synchronization context.

Overloads without a scope use `EventChannelScope.Default`.

Server background services, controllers, and features that aren't executing in a Blazor circuit can use `IServerEventPublisher` and must provide an explicit principal. This preserves the same channel and event authorization pipeline:

```csharp
await serverEvents.PublishAsync<FactoryChannel, MachineTelemetryReported>(
    plantScope,
    telemetry,
    servicePrincipal,
    EventOrigin.System,
    cancellationToken: cancellationToken);
```

## Local document events

Declare the local channel explicitly:

```csharp
[EventName("ui.cart.changed")]
public sealed record CartChanged(int Count)
    : IEventRequest,
      IEventFor<LocalPageChannel>;
```

```csharp
await eventManager.PublishAsync<LocalPageChannel, CartChanged>(
    new CartChanged(3));
```

The local bridge initializes lazily. `EventBridgeProvider` remains available when an application wants to initialize it eagerly, but is not required for normal publish/subscribe usage.

Local means the current browser document. It does not include other tabs or users.

## Native .NET client (including Avalonia)

Reference `BlazorFeatures.Base.Client` and `BlazorFeatures.Tools.Client`. Build the
application's service provider once and keep a DI scope for the window or signed-in
session. Use the same scope for the managers and their subscriptions.

```csharp
using BlazorFeatures.Base.Client.Extensions;
using BlazorFeatures.Tools.Client;
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Client.Events.Channels;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

var backend = new Uri("https://example.com/");
// Obtain this callback from the application's authentication service.
var session = new DesktopBackend(backend, tokenProvider.GetTokenAsync);
var services = new ServiceCollection();
services.AddLogging();
services.AddSingleton(session);
services.AddScoped<HttpClient>(provider =>
{
    var config = provider.GetRequiredService<DesktopBackend>();
    return new HttpClient(new BackendBearerHandler(config)) { BaseAddress = config.Address };
});

services.AddFeatures(config =>
{
    // Include the feature assemblies containing the event definitions used by this client.
    config.AddAssemblyContaining<MyClientAssemblyMarker>();
    config.AddAssemblyContaining<BlazorFeaturesToolsClientAssemblyMarker>();
});
services.AddEventChannel<FactoryChannel, DesktopFactoryChannel>();

await using var provider = services.BuildServiceProvider();
provider.UseFeatures();
await using var desktopScope = provider.CreateAsyncScope();
// Keep this scope alive while the Avalonia window or session uses its services.
var events = desktopScope.ServiceProvider.GetRequiredService<IEventManager>();
```

```csharp
using System.Net.Http.Headers;
using BlazorFeatures.Tools.Client.Events;
using BlazorFeatures.Tools.Client.Events.Channels;
using Microsoft.AspNetCore.SignalR.Client;

public sealed record DesktopBackend(Uri Address, Func<Task<string?>> GetAccessTokenAsync);

public sealed class DesktopFactoryChannel(IEventDispatcher dispatcher, DesktopBackend backend)
    : NativeSignalREventChannel<FactoryChannel>(dispatcher)
{
    public override string Name => "factory"; // Same channel name as on the server.

    protected override HubConnection CreateConnection() => new HubConnectionBuilder()
        .WithUrl(new Uri(backend.Address, "hubs/events/factory"), options =>
        {
            options.AccessTokenProvider = backend.GetAccessTokenAsync;
        })
        .WithAutomaticReconnect()
        .Build();
}

public sealed class BackendBearerHandler(DesktopBackend backend) : DelegatingHandler(new HttpClientHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await backend.GetAccessTokenAsync();
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken);
    }
}
```

Use the existing typed `SubscribeAsync` and `PublishAsync` calls. Dispose subscriptions
when the view closes and dispatch UI changes through Avalonia's `Dispatcher.UIThread`.
For durable operations, resolve `IDurableOperationManager` from the same scope.
It uses the configured `HttpClient` for both REST and SSE. The ASP.NET Core host
maps `MapSignalREventHub` and `MapDurableOperationEndpoints` as usual, with an
authentication scheme that accepts the desktop access token.

### Using the protocol directly

Reference `BlazorFeatures.Tools.Abstractions` plus the official `Microsoft.AspNetCore.SignalR.Client` package:

```csharp
var connection = new HubConnectionBuilder()
    .WithUrl("https://example.com/hubs/events/factory", options =>
    {
        options.AccessTokenProvider = tokenProvider.GetTokenAsync;
    })
    .WithAutomaticReconnect()
    .Build();

connection.On<EventEnvelope>(
    EventProtocol.ReceiveMethodName,
    envelope => HandleEventAsync(envelope));

await connection.StartAsync(cancellationToken);

var scope = EventChannelScope.Create("plant", "42");
await connection.InvokeAsync(EventProtocol.JoinMethodName, scope, cancellationToken);

var request = new EventPublishRequest
{
    EventId = Guid.NewGuid(),
    EventName = "factory.machine-telemetry",
    EventVersion = 1,
    Scope = scope,
    Payload = JsonSerializer.SerializeToElement(
        new MachineTelemetryReported(
            "machine-17",
            72.5m,
            DateTimeOffset.UtcNow)),
    CorrelationId = Guid.NewGuid()
};

FeatureResponse<EventResponse> result =
    await connection.InvokeAsync<FeatureResponse<EventResponse>>(
        EventProtocol.PublishMethodName,
        request,
        cancellationToken);
```

The server ignores client-controlled origin, channel name, connection ID, and server timestamp because these fields are not part of `EventPublishRequest`. They are added to `EventEnvelope` only after authorization and feature execution.

## Security boundaries

Authorization is deliberately layered:

1. endpoint policy: may the principal connect to this Hub;
2. `AuthorizeJoinAsync`: may it receive events for this scope;
3. `AuthorizePublishAsync`: may it publish into this scope;
4. optional BlazorFeatures `IBaseFeatureAuthorization`;
5. `AuthorizeEventAsync`: may it invoke this specific event and payload.

The SignalR principal is propagated to both BlazorFeatures authorization layers. Browser-side authorization is advisory only; all authoritative checks run again on the server.

Membership in a channel scope grants visibility to every event sent to that scope. Put events with different read permissions in a different channel or narrower scope.

Configure ASP.NET Core rate limiting on Hub endpoints exposed to untrusted networks. The package additionally limits payload size, scope length, scopes per connection, concurrent Hub invocations, and duplicate event IDs.

## Reliability and scale-out

The default `IServerEventRouter` is process-local and uses one bounded queue per Interactive Server endpoint. A slow circuit cannot block another circuit; when its queue is full, new delivery attempts are dropped and logged.

For multiple application nodes, replace both:

- SignalR transport with Azure SignalR or a SignalR backplane;
- `IServerEventRouter` and `IEventDeduplicationStore` with distributed implementations.

SignalR is not durable storage. For offline devices or critical commands, persist the command and use SignalR as the live notification path. A device should acknowledge completion with a separate event carrying the original correlation ID.

## Protocol defaults

- JSON wire format with web defaults;
- event names and versions are explicit;
- default maximum payload: 64 KiB;
- default maximum scopes per connection: 32;
- duplicate successful event IDs retained for 10 minutes;
- publisher receives its own event by default;
- server-circuit queues contain 256 events by default;
- no durable replay.
