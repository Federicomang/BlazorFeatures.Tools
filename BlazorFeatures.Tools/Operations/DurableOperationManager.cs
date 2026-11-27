using BlazorFeatures.Abstractions.Options;
using BlazorFeatures.Base;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;

namespace BlazorFeatures.Tools.Client.Operations;

public sealed class DurableOperationClientOptions : IFeatureOptions
{
    public string RoutePrefix { get; set; } = DurableOperationProtocol.DefaultRoutePrefix;
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);
}

public interface IOperationCursorStore
{
    ValueTask<long?> GetAsync(Guid operationId, CancellationToken cancellationToken = default);
    ValueTask SetAsync(Guid operationId, long cursor, CancellationToken cancellationToken = default);
    ValueTask RemoveAsync(Guid operationId, CancellationToken cancellationToken = default);
}

internal sealed class BrowserOperationCursorStore(IJSRuntime jsRuntime) : IOperationCursorStore
{
    private static string Key(Guid operationId) => $"BlazorFeatures.Tools.Operations:{operationId:N}";

    public async ValueTask<long?> GetAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        var value = await jsRuntime.InvokeAsync<string?>("sessionStorage.getItem", cancellationToken, Key(operationId));
        return long.TryParse(value, out var cursor) ? cursor : null;
    }

    public ValueTask SetAsync(Guid operationId, long cursor, CancellationToken cancellationToken = default)
        => jsRuntime.InvokeVoidAsync("sessionStorage.setItem", cancellationToken, Key(operationId), cursor.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public ValueTask RemoveAsync(Guid operationId, CancellationToken cancellationToken = default)
        => jsRuntime.InvokeVoidAsync("sessionStorage.removeItem", cancellationToken, Key(operationId));
}

public interface IDurableOperationManager
{
    Task<DurableOperationSnapshot> StartAsync<TInput>(string operationType, TInput input, string? idempotencyKey = null, CancellationToken cancellationToken = default);
    Task<DurableOperationSnapshot?> GetAsync(Guid operationId, CancellationToken cancellationToken = default);
    Task<OperationListPage> ListAsync(bool activeOnly = false, string? operationType = null, int pageSize = 20, CancellationToken cancellationToken = default);
    Task<DurableOperationSnapshot?> CancelAsync(Guid operationId, string? reason = null, CancellationToken cancellationToken = default);
    Task<DurableOperationSnapshot?> RetryAsync(Guid operationId, CancellationToken cancellationToken = default);
    Task<DurableOperationResult?> GetResultAsync(Guid operationId, CancellationToken cancellationToken = default);
    ValueTask<IAsyncDisposable> SubscribeAsync(Guid operationId, Func<DurableOperationEvent, CancellationToken, ValueTask> handler, CancellationToken cancellationToken = default);
}

internal class HttpDurableOperationManager(
    HttpClient httpClient,
    IOperationCursorStore cursorStore,
    IOptions<DurableOperationClientOptions> options,
    IOptions<JsonSerializerOptions>? jsonOptions = null) : IDurableOperationManager
{
    private readonly JsonSerializerOptions serializerOptions = jsonOptions?.Value ?? new(JsonSerializerDefaults.Web);
    protected DurableOperationClientOptions Options { get; } = options.Value;

    public async Task<DurableOperationSnapshot> StartAsync<TInput>(string operationType, TInput input, string? idempotencyKey = null, CancellationToken cancellationToken = default)
    {
        var request = new StartOperationRequest
        {
            Input = JsonSerializer.SerializeToElement(input, serializerOptions),
            IdempotencyKey = idempotencyKey
        };
        using var message = new HttpRequestMessage(HttpMethod.Post, $"{Root}/{Uri.EscapeDataString(operationType)}")
        {
            Content = JsonContent.Create(request, options: serializerOptions)
        };
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
            message.Headers.TryAddWithoutValidation(DurableOperationProtocol.IdempotencyKeyHeader, idempotencyKey);
        using var response = await Client.SendAsync(message, cancellationToken);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<DurableOperationSnapshot>(serializerOptions, cancellationToken))!;
    }

    public async Task<DurableOperationSnapshot?> GetAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        using var response = await Client.GetAsync($"{Root}/{operationId}", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DurableOperationSnapshot>(serializerOptions, cancellationToken);
    }

    public async Task<OperationListPage> ListAsync(bool activeOnly = false, string? operationType = null, int pageSize = 20, CancellationToken cancellationToken = default)
    {
        var uri = $"{Root}?active={activeOnly.ToString().ToLowerInvariant()}&pageSize={pageSize}";
        if (!string.IsNullOrWhiteSpace(operationType)) uri += $"&type={Uri.EscapeDataString(operationType)}";
        return (await Client.GetFromJsonAsync<OperationListPage>(uri, serializerOptions, cancellationToken))!;
    }

    public Task<DurableOperationSnapshot?> CancelAsync(Guid operationId, string? reason = null, CancellationToken cancellationToken = default)
        => PostForSnapshotAsync($"{Root}/{operationId}/cancel", new CancelOperationRequest { Reason = reason }, cancellationToken);

    public Task<DurableOperationSnapshot?> RetryAsync(Guid operationId, CancellationToken cancellationToken = default)
        => PostForSnapshotAsync($"{Root}/{operationId}/retry", null, cancellationToken);

    public async Task<DurableOperationResult?> GetResultAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        using var response = await Client.GetAsync($"{Root}/{operationId}/result", cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DurableOperationResult>(serializerOptions, cancellationToken);
    }

    public ValueTask<IAsyncDisposable> SubscribeAsync(Guid operationId, Func<DurableOperationEvent, CancellationToken, ValueTask> handler, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var lease = new HttpOperationSubscription(this, operationId, handler, cursorStore, serializerOptions, cancellationToken);
        lease.Start();
        return ValueTask.FromResult<IAsyncDisposable>(lease);
    }

    protected HttpClient Client => httpClient;
    protected string Root => Options.RoutePrefix.TrimEnd('/');

    private async Task<DurableOperationSnapshot?> PostForSnapshotAsync(string uri, object? body, CancellationToken cancellationToken)
    {
        using var response = await Client.PostAsJsonAsync(uri, body ?? new { }, serializerOptions, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<DurableOperationSnapshot>(serializerOptions, cancellationToken);
    }

    private sealed class HttpOperationSubscription(
        HttpDurableOperationManager manager,
        Guid operationId,
        Func<DurableOperationEvent, CancellationToken, ValueTask> handler,
        IOperationCursorStore cursorStore,
        JsonSerializerOptions serializerOptions,
        CancellationToken outerCancellation) : IAsyncDisposable
    {
        private readonly CancellationTokenSource cancellation = CancellationTokenSource.CreateLinkedTokenSource(outerCancellation);
        private Task? worker;

        public void Start() => worker = RunAsync();

        private async Task RunAsync()
        {
            while (!cancellation.IsCancellationRequested)
            {
                var cursor = await cursorStore.GetAsync(operationId, cancellation.Token) ?? 0;
                using var request = new HttpRequestMessage(HttpMethod.Get, $"{manager.Root}/{operationId}/stream");
                request.Headers.Accept.ParseAdd("text/event-stream");
                if (cursor > 0)
                    request.Headers.TryAddWithoutValidation(DurableOperationProtocol.LastEventIdHeader, cursor.ToString(System.Globalization.CultureInfo.InvariantCulture));
                try
                {
                    using var response = await manager.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation.Token);
                    if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return;
                    response.EnsureSuccessStatusCode();
                    await using var stream = await response.Content.ReadAsStreamAsync(cancellation.Token);
                    var parser = SseParser.Create(stream, static (_, data) => Encoding.UTF8.GetString(data));
                    await foreach (var item in parser.EnumerateAsync(cancellation.Token))
                    {
                        var operationEvent = JsonSerializer.Deserialize<DurableOperationEvent>(item.Data, serializerOptions);
                        if (operationEvent is null) continue;
                        await handler(operationEvent, cancellation.Token);
                        await cursorStore.SetAsync(operationId, operationEvent.Id, cancellation.Token);
                    }
                    var snapshot = await manager.GetAsync(operationId, cancellation.Token);
                    if (snapshot is null || snapshot.Status.IsTerminal()) return;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return; }
                catch (HttpRequestException) { }
                await Task.Delay(manager.Options.ReconnectDelay, cancellation.Token);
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

public static class DurableOperationClientServiceCollectionExtensions
{
    public static IServiceCollection AddDurableOperationClient(this IServiceCollection services, Action<DurableOperationClientOptions>? configure = null)
    {
        if (configure is not null) services.Configure(configure);
        else services.AddOptions<DurableOperationClientOptions>();
        services.TryAddScoped<IOperationCursorStore, BrowserOperationCursorStore>();
        services.TryAddScoped<IDurableOperationManager, HttpDurableOperationManager>();
        return services;
    }
}

public sealed class DurableOperationClientRegistration : IFeatureRegistrationHandler
{
    public static void BeforeRegistration(FeatureRegistrationConfig config)
        => config.Services.AddDurableOperationClient();

    public static void AfterRegistration(IServiceProvider services) { }
}
