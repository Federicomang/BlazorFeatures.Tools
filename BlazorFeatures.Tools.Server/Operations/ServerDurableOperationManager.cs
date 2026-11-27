using BlazorFeatures.Base;
using BlazorFeatures.Tools.Client.Operations;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace BlazorFeatures.Tools.Server.Operations;

internal sealed class ServerDurableOperationManager(
    IDurableOperationService service,
    IOperationLiveNotifier notifier,
    IOperationCursorStore cursorStore,
    AuthenticationStateProvider authenticationStateProvider,
    IOptions<DurableOperationServerOptions> options,
    IOptions<JsonSerializerOptions>? jsonOptions = null) : IDurableOperationManager
{
    private readonly JsonSerializerOptions serializerOptions = jsonOptions?.Value ?? new(JsonSerializerDefaults.Web);

    public async Task<DurableOperationSnapshot> StartAsync<TInput>(string operationType, TInput input, string? idempotencyKey = null, CancellationToken cancellationToken = default)
        => await service.StartAsync(
            operationType,
            JsonSerializer.SerializeToElement(input, serializerOptions),
            idempotencyKey,
            (await authenticationStateProvider.GetAuthenticationStateAsync()).User,
            cancellationToken);

    public async Task<DurableOperationSnapshot?> GetAsync(Guid operationId, CancellationToken cancellationToken = default)
        => await service.GetAsync(operationId, (await authenticationStateProvider.GetAuthenticationStateAsync()).User, cancellationToken);

    public async Task<OperationListPage> ListAsync(bool activeOnly = false, string? operationType = null, int pageSize = 20, CancellationToken cancellationToken = default)
        => await service.ListAsync(operationType, activeOnly, pageSize, null, (await authenticationStateProvider.GetAuthenticationStateAsync()).User, cancellationToken);

    public async Task<DurableOperationSnapshot?> CancelAsync(Guid operationId, string? reason = null, CancellationToken cancellationToken = default)
        => await service.CancelAsync(operationId, reason, (await authenticationStateProvider.GetAuthenticationStateAsync()).User, cancellationToken);

    public async Task<DurableOperationSnapshot?> RetryAsync(Guid operationId, CancellationToken cancellationToken = default)
        => await service.RetryAsync(operationId, (await authenticationStateProvider.GetAuthenticationStateAsync()).User, cancellationToken);

    public async Task<DurableOperationResult?> GetResultAsync(Guid operationId, CancellationToken cancellationToken = default)
        => await service.GetResultAsync(operationId, (await authenticationStateProvider.GetAuthenticationStateAsync()).User, cancellationToken);

    public ValueTask<IAsyncDisposable> SubscribeAsync(Guid operationId, Func<DurableOperationEvent, CancellationToken, ValueTask> handler, CancellationToken cancellationToken = default)
    {
        var subscription = new ServerSubscription(
            operationId,
            handler,
            service,
            notifier,
            cursorStore,
            authenticationStateProvider,
            options.Value.EventPageSize,
            cancellationToken);
        subscription.Start();
        return ValueTask.FromResult<IAsyncDisposable>(subscription);
    }

    private sealed class ServerSubscription(
        Guid operationId,
        Func<DurableOperationEvent, CancellationToken, ValueTask> handler,
        IDurableOperationService service,
        IOperationLiveNotifier notifier,
        IOperationCursorStore cursorStore,
        AuthenticationStateProvider authenticationStateProvider,
        int pageSize,
        CancellationToken outerCancellation) : IAsyncDisposable
    {
        private readonly CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(outerCancellation);
        private Task? worker;

        public void Start() => worker = RunAsync();

        private async Task RunAsync()
        {
            var user = (await authenticationStateProvider.GetAuthenticationStateAsync()).User;
            var cursor = await cursorStore.GetAsync(operationId, cancellation.Token) ?? 0;
            while (!cancellation.IsCancellationRequested)
            {
                var page = await service.GetEventsAsync(operationId, cursor, pageSize, user, cancellation.Token);
                if (page is null) return;
                foreach (var item in page.Items)
                {
                    await handler(item, cancellation.Token);
                    cursor = item.Id;
                    await cursorStore.SetAsync(operationId, cursor, cancellation.Token);
                }
                if (page.HasMore) continue;
                var snapshot = await service.GetAsync(operationId, user, cancellation.Token);
                if (snapshot is null || (snapshot.Status.IsTerminal() && cursor >= (snapshot.LastEventId ?? 0)))
                    return;
                var version = await notifier.GetVersionAsync(operationId);
                await notifier.WaitForChangeAsync(operationId, version, cancellation.Token);
            }
        }

        public async ValueTask DisposeAsync()
        {
            cancellation.Cancel();
            if (worker is not null)
            {
                try { await worker; }
                catch (OperationCanceledException) { }
            }
            cancellation.Dispose();
        }
    }
}

public sealed class DurableOperationServerRegistration : IFeatureRegistrationHandler
{
    public static void BeforeRegistration(FeatureRegistrationConfig config)
    {
        var services = config.Services;
        services.AddDurableOperationClient();
        services.AddDurableOperations();
        services.AddDurableOperationsFromFeatureAssemblies(config.Registry);
        services.AddScoped<ServerDurableOperationManager>();
        services.Replace(ServiceDescriptor.Scoped<IDurableOperationManager>(provider =>
            provider.GetRequiredService<ServerDurableOperationManager>()));
    }

    public static void AfterRegistration(IServiceProvider services) { }
}
