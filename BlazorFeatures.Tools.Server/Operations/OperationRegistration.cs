using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using BlazorFeatures.Base;
using System.Reflection;
using System.Text.Json;

namespace BlazorFeatures.Tools.Server.Operations;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class DurableOperationAttribute(string operationType) : Attribute
{
    public string OperationType { get; } = operationType;

    public int Version { get; init; } = 1;

    public string Queue { get; init; } = "operations";
}

public sealed class DurableOperationServerRegistration : IFeatureRegistrationHandler
{
    public static void BeforeRegistration(FeatureRegistrationConfig config)
    {
        config.Services.AddDurableOperations();
        config.Services.AddDurableOperationsFromFeatureAssemblies(config.Registry);
    }

    public static void AfterRegistration(IServiceProvider services) { }
}

public static class DurableOperationServiceCollectionExtensions
{
    public static IServiceCollection AddDurableOperations(
        this IServiceCollection services,
        Action<DurableOperationServerOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<DurableOperationServerOptions>()
            .Validate(value => value.EventPageSize > 0, "EventPageSize must be positive.")
            .Validate(value => value.MaximumEventPageSize >= value.EventPageSize, "MaximumEventPageSize must be at least EventPageSize.")
            .Validate(value => value.EventBufferCapacity > 0, "EventBufferCapacity must be positive.")
            .Validate(value => value.EventBatchSize > 0, "EventBatchSize must be positive.")
            .Validate(value => value.HeartbeatInterval > TimeSpan.Zero, "HeartbeatInterval must be positive.")
            .ValidateOnStart();
        if (configure is not null)
            options.Configure(configure);

        services.TryAddSingleton<IDurableOperationRegistry, DurableOperationRegistry>();
        services.TryAddSingleton<IDurableOperationStore, InMemoryDurableOperationStore>();
        services.TryAddSingleton<IOperationLiveNotifier, OperationLiveNotifier>();
        services.TryAddSingleton<IOperationAuthorizationService, OwnerOperationAuthorizationService>();
        services.TryAddScoped<IDurableOperationService, DurableOperationService>();
        services.TryAddScoped<IOperationRunner, OperationRunner>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, PendingOperationRecoveryService>());
        return services;
    }

    public static IServiceCollection AddDurableOperation<THandler, TInput, TResult>(
        this IServiceCollection services,
        string operationType,
        int version = 1,
        string queue = "operations")
        where THandler : class, IDurableOperationHandler<TInput, TResult>
    {
        return services.AddDurableOperation(
            typeof(THandler),
            typeof(TInput),
            typeof(TResult),
            operationType,
            version,
            queue);
    }

    public static IServiceCollection AddDurableOperationsFromAssemblies(
        this IServiceCollection services,
        params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(assemblies);
        return services.AddDurableOperationsFromTypes(assemblies
            .Distinct()
            .SelectMany(GetLoadableTypes));
    }

    internal static IServiceCollection AddDurableOperationsFromFeatureAssemblies(
        this IServiceCollection services,
        IFeatureRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return services.AddDurableOperationsFromTypes(registry.Assemblies.SelectMany(descriptor => descriptor.Types));
    }

    internal static IServiceCollection AddDurableOperationsFromTypes(
        this IServiceCollection services,
        IEnumerable<Type> types)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(types);

        var registrations = types
            .Where(type => type is { IsClass: true, IsAbstract: false } && !type.ContainsGenericParameters)
            .Select(type => (Handler: type, Attribute: type.GetCustomAttribute<DurableOperationAttribute>()))
            .Where(candidate => candidate.Attribute is not null)
            .OrderBy(candidate => candidate.Handler.FullName, StringComparer.Ordinal)
            .ToArray();

        var operationTypes = new HashSet<string>(
            services
                .Where(descriptor => descriptor.ServiceType == typeof(DurableOperationDefinition))
                .Select(descriptor => descriptor.ImplementationInstance)
                .OfType<DurableOperationDefinition>()
                .Select(definition => definition.OperationType),
            StringComparer.OrdinalIgnoreCase);

        foreach (var (handler, attribute) in registrations)
        {
            var contracts = handler.GetInterfaces()
                .Where(candidate => candidate.IsGenericType
                    && candidate.GetGenericTypeDefinition() == typeof(IDurableOperationHandler<,>))
                .ToArray();

            if (contracts.Length != 1)
            {
                throw new InvalidOperationException(
                    $"Durable operation handler '{handler.FullName}' must implement exactly one closed " +
                    $"{nameof(IDurableOperationHandler<object, object>)} contract.");
            }

            ValidateMetadata(attribute!, handler);
            if (!operationTypes.Add(attribute!.OperationType))
            {
                throw new InvalidOperationException(
                    $"Durable operation type '{attribute.OperationType}' is registered more than once.");
            }

            var arguments = contracts[0].GetGenericArguments();
            services.AddDurableOperation(
                handler,
                arguments[0],
                arguments[1],
                attribute.OperationType,
                attribute.Version,
                attribute.Queue);
        }

        return services;
    }

    private static IServiceCollection AddDurableOperation(
        this IServiceCollection services,
        Type handlerType,
        Type inputType,
        Type resultType,
        string operationType,
        int version,
        string queue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationType);
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        if (version <= 0) throw new ArgumentOutOfRangeException(nameof(version));

        var handlerContract = typeof(IDurableOperationHandler<,>).MakeGenericType(inputType, resultType);
        services.AddScoped(handlerType);
        services.AddScoped(handlerContract, provider => provider.GetRequiredService(handlerType));

        var cancellationContract = typeof(IDurableOperationCancellationHandler<>).MakeGenericType(inputType);
        if (cancellationContract.IsAssignableFrom(handlerType))
            services.AddScoped(cancellationContract, provider => provider.GetRequiredService(handlerType));

        services.AddSingleton(new DurableOperationDefinition(
            operationType,
            version,
            inputType,
            resultType,
            handlerType,
            queue));
        return services;
    }

    private static void ValidateMetadata(DurableOperationAttribute attribute, Type handler)
    {
        if (string.IsNullOrWhiteSpace(attribute.OperationType))
            throw new InvalidOperationException($"Durable operation handler '{handler.FullName}' has an empty operation type.");
        if (attribute.Version <= 0)
            throw new InvalidOperationException($"Durable operation handler '{handler.FullName}' has an invalid version.");
        if (string.IsNullOrWhiteSpace(attribute.Queue))
            throw new InvalidOperationException($"Durable operation handler '{handler.FullName}' has an empty queue.");
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            throw new InvalidOperationException(
                $"Unable to scan durable operation assembly '{assembly.FullName}'.",
                exception);
        }
    }
}

public static class DurableOperationEndpointExtensions
{
    public static RouteGroupBuilder MapDurableOperationEndpoints(this IEndpointRouteBuilder endpoints, string? prefix = null)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        prefix ??= endpoints.ServiceProvider.GetRequiredService<IOptions<DurableOperationServerOptions>>().Value.RoutePrefix;
        var group = endpoints.MapGroup(prefix);

        group.MapPost("/{operationType}", StartAsync);
        group.MapGet("/", ListAsync);
        group.MapGet("/{operationId:guid}", GetAsync);
        group.MapGet("/{operationId:guid}/events", GetEventsAsync);
        group.MapGet("/{operationId:guid}/stream", StreamAsync);
        group.MapPost("/{operationId:guid}/cancel", CancelAsync);
        group.MapPost("/{operationId:guid}/retry", RetryAsync);
        group.MapGet("/{operationId:guid}/result", GetResultAsync);
        return group;
    }

    private static async Task<IResult> StartAsync(string operationType, StartOperationRequest request, HttpContext context, IDurableOperationService service)
    {
        try
        {
            var key = context.Request.Headers[DurableOperationProtocol.IdempotencyKeyHeader].FirstOrDefault() ?? request.IdempotencyKey;
            var result = await service.StartAsync(operationType, request.Input, key, context.User, context.RequestAborted);
            return Results.Accepted(result.Links.Status, result);
        }
        catch (KeyNotFoundException exception) { return Problem(StatusCodes.Status404NotFound, exception.Message); }
        catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
        catch (JsonException exception) { return Problem(StatusCodes.Status400BadRequest, exception.Message); }
    }

    private static async Task<IResult> GetAsync(Guid operationId, HttpContext context, IDurableOperationService service)
    {
        var result = await service.GetAsync(operationId, context.User, context.RequestAborted);
        return result is null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> ListAsync(string? type, bool? active, int? pageSize, string? cursor, HttpContext context, IDurableOperationService service)
    {
        try
        {
            return Results.Ok(await service.ListAsync(type, active ?? false, pageSize ?? 20, cursor, context.User, context.RequestAborted));
        }
        catch (UnauthorizedAccessException) { return Results.Unauthorized(); }
    }

    private static async Task<IResult> GetEventsAsync(Guid operationId, long? after, int? limit, HttpContext context, IDurableOperationService service, IOptions<DurableOperationServerOptions> options)
    {
        var result = await service.GetEventsAsync(operationId, Math.Max(0, after ?? 0), limit ?? options.Value.EventPageSize, context.User, context.RequestAborted);
        return result is null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> CancelAsync(Guid operationId, CancelOperationRequest? request, HttpContext context, IDurableOperationService service)
    {
        var result = await service.CancelAsync(operationId, request?.Reason, context.User, context.RequestAborted);
        return result is null ? Results.NotFound() : Results.Accepted(result.Links.Status, result);
    }

    private static async Task<IResult> RetryAsync(Guid operationId, HttpContext context, IDurableOperationService service)
    {
        try
        {
            var result = await service.RetryAsync(operationId, context.User, context.RequestAborted);
            return result is null ? Results.NotFound() : Results.Accepted(result.Links.Status, result);
        }
        catch (InvalidOperationException exception) { return Problem(StatusCodes.Status409Conflict, exception.Message); }
    }

    private static async Task<IResult> GetResultAsync(Guid operationId, HttpContext context, IDurableOperationService service)
    {
        try
        {
            var result = await service.GetResultAsync(operationId, context.User, context.RequestAborted);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (InvalidOperationException exception) { return Problem(StatusCodes.Status409Conflict, exception.Message); }
    }

    private static async Task StreamAsync(
        Guid operationId,
        long? after,
        HttpContext context,
        IDurableOperationService service,
        IOperationLiveNotifier notifier,
        IOptions<DurableOperationServerOptions> options,
        IOptions<JsonSerializerOptions>? jsonOptions)
    {
        var cursor = ParseCursor(context.Request.Headers[DurableOperationProtocol.LastEventIdHeader].FirstOrDefault(), after);
        var snapshot = await service.GetAsync(operationId, context.User, context.RequestAborted);
        if (snapshot is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-store";
        var serializer = jsonOptions?.Value ?? new(JsonSerializerDefaults.Web);

        while (!context.RequestAborted.IsCancellationRequested)
        {
            var page = await service.GetEventsAsync(operationId, cursor, options.Value.EventPageSize, context.User, context.RequestAborted);
            if (page is null) return;
            foreach (var item in page.Items)
            {
                await context.Response.WriteAsync($"id: {item.Id}\n", context.RequestAborted);
                await context.Response.WriteAsync($"event: {SanitizeEventType(item.EventType)}\n", context.RequestAborted);
                var json = JsonSerializer.Serialize(item, serializer);
                foreach (var line in json.Split('\n'))
                    await context.Response.WriteAsync($"data: {line}\n", context.RequestAborted);
                await context.Response.WriteAsync("\n", context.RequestAborted);
                cursor = item.Id;
            }
            await context.Response.Body.FlushAsync(context.RequestAborted);
            if (page.HasMore) continue;

            snapshot = await service.GetAsync(operationId, context.User, context.RequestAborted);
            if (snapshot is null || (snapshot.Status.IsTerminal() && cursor >= (snapshot.LastEventId ?? 0)))
                return;

            var version = await notifier.GetVersionAsync(operationId);
            using var heartbeat = new CancellationTokenSource(options.Value.HeartbeatInterval);
            using var combined = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, heartbeat.Token);
            try
            {
                await notifier.WaitForChangeAsync(operationId, version, combined.Token);
            }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                await context.Response.WriteAsync($": heartbeat {DateTimeOffset.UtcNow:O}\n\n", context.RequestAborted);
                await context.Response.Body.FlushAsync(context.RequestAborted);
            }
        }
    }

    private static long ParseCursor(string? header, long? query)
        => long.TryParse(header, out var parsed) && parsed >= 0 ? parsed : Math.Max(0, query ?? 0);

    private static string SanitizeEventType(string eventType)
        => eventType.Replace("\r", string.Empty, StringComparison.Ordinal).Replace("\n", string.Empty, StringComparison.Ordinal);

    private static IResult Problem(int status, string detail)
        => Results.Problem(statusCode: status, detail: detail);
}

internal sealed class PendingOperationRecoveryService(
    IServiceScopeFactory scopeFactory,
    IOperationLiveNotifier notifier,
    IOptions<DurableOperationServerOptions> options,
    IOptions<JsonSerializerOptions>? jsonOptions = null) : BackgroundService
{
    private readonly JsonSerializerOptions serializerOptions = jsonOptions?.Value ?? new(JsonSerializerDefaults.Web);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.RecoveryInterval);
        try
        {
            do
            {
                await RecoverAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RecoverAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IDurableOperationStore>();
        var scheduler = scope.ServiceProvider.GetService<IOperationScheduler>();
        if (scheduler is null) return;
        foreach (var operation in await store.ListPendingAsync(100, cancellationToken))
        {
            var jobId = await scheduler.ScheduleAsync(operation.Id, operation.Queue, cancellationToken);
            if (!await store.MarkScheduledAsync(operation.Id, scheduler.Name, jobId, DateTimeOffset.UtcNow, cancellationToken))
                continue;
            await store.AppendEventsAsync(operation.Id,
                [new PendingOperationEvent(Guid.NewGuid(), DurableOperationEventTypes.Scheduled,
                    JsonSerializer.SerializeToElement(new { scheduler = scheduler.Name, schedulerJobId = jobId }, serializerOptions),
                    DateTimeOffset.UtcNow)], cancellationToken);
            await notifier.PublishAsync(operation.Id);
        }
    }
}
