using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Text.Json;
using System.Threading.Channels;

namespace BlazorFeatures.Tools.Server.Operations;

public interface IDurableOperationHandler<in TInput, TResult>
{
    Task<TResult> ExecuteAsync(TInput input, IDurableOperationContext context, CancellationToken cancellationToken);
}

public interface IDurableOperationCancellationHandler<in TInput>
{
    Task CancelExternalAsync(TInput input, IDurableOperationContext context, CancellationToken cancellationToken);
}

public interface IDurableOperationContext
{
    Guid OperationId { get; }
    bool IsCancellationRequested { get; }
    ValueTask PublishAsync<TEvent>(string eventType, TEvent payload, CancellationToken cancellationToken = default);
    ValueTask PublishAndSaveCheckpointAsync<TEvent, TCheckpoint>(string eventType, TEvent payload, TCheckpoint checkpoint, CancellationToken cancellationToken = default);
    Task ReportProgressAsync(decimal? progress, string? message = null, CancellationToken cancellationToken = default);
    Task SaveCheckpointAsync<TCheckpoint>(TCheckpoint checkpoint, CancellationToken cancellationToken = default);
    Task<TCheckpoint?> GetCheckpointAsync<TCheckpoint>(CancellationToken cancellationToken = default);
}

public sealed record DurableOperationDefinition(
    string OperationType,
    int Version,
    Type InputType,
    Type ResultType,
    Type HandlerType,
    string Queue);

public interface IDurableOperationRegistry
{
    DurableOperationDefinition Get(string operationType);
    bool TryGet(string operationType, out DurableOperationDefinition? definition);
    IReadOnlyCollection<DurableOperationDefinition> Definitions { get; }
}

internal sealed class DurableOperationRegistry(IEnumerable<DurableOperationDefinition> definitions) : IDurableOperationRegistry
{
    private readonly IReadOnlyDictionary<string, DurableOperationDefinition> byType = Build(definitions);

    public IReadOnlyCollection<DurableOperationDefinition> Definitions => [.. byType.Values];

    public DurableOperationDefinition Get(string operationType)
        => byType.TryGetValue(operationType, out var definition)
            ? definition
            : throw new KeyNotFoundException($"Durable operation type '{operationType}' is not registered.");

    public bool TryGet(string operationType, out DurableOperationDefinition? definition)
        => byType.TryGetValue(operationType, out definition);

    private static IReadOnlyDictionary<string, DurableOperationDefinition> Build(IEnumerable<DurableOperationDefinition> definitions)
    {
        var result = new Dictionary<string, DurableOperationDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in definitions)
        {
            if (!result.TryAdd(definition.OperationType, definition))
                throw new InvalidOperationException($"Durable operation type '{definition.OperationType}' is registered more than once.");
        }
        return result;
    }
}

public interface IOperationRunner
{
    Task RunAsync(Guid operationId, CancellationToken cancellationToken = default);
}

internal sealed class OperationRunner(
    IServiceScopeFactory scopeFactory,
    IDurableOperationStore store,
    IDurableOperationRegistry registry,
    IOperationLiveNotifier notifier,
    IOptions<JsonSerializerOptions>? jsonOptions,
    IOptions<DurableOperationServerOptions> serverOptions) : IOperationRunner
{
    private readonly JsonSerializerOptions serializerOptions = jsonOptions?.Value ?? new(JsonSerializerDefaults.Web);

    public async Task RunAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        var operation = await store.GetAsync(operationId, cancellationToken);
        if (operation is null || operation.Status.IsTerminal())
            return;

        if (!await store.TryStartAsync(operationId, DateTimeOffset.UtcNow, cancellationToken))
            return;

        await using var scope = scopeFactory.CreateAsyncScope();
        operation = await store.GetAsync(operationId, cancellationToken)
            ?? throw new InvalidOperationException($"Operation '{operationId}' disappeared after it was started.");
        var definition = registry.Get(operation.OperationType);
        var context = new DurableOperationExecutionContext(
            operation,
            store,
            notifier,
            serializerOptions,
            serverOptions.Value);

        await context.StartAsync(cancellationToken);
        try
        {
            await context.PublishAsync(DurableOperationEventTypes.Started, new { operationId }, cancellationToken);
            var input = JsonSerializer.Deserialize(operation.InputJson, definition.InputType, serializerOptions)
                ?? throw new JsonException($"Unable to deserialize input for operation '{operation.OperationType}'.");
            var handler = scope.ServiceProvider.GetRequiredService(definition.HandlerType);
            var handlerInterface = typeof(IDurableOperationHandler<,>).MakeGenericType(definition.InputType, definition.ResultType);
            var executeMethod = handlerInterface.GetMethod(nameof(IDurableOperationHandler<object, object>.ExecuteAsync))!;

            object? result;
            try
            {
                var task = (Task)executeMethod.Invoke(handler, [input, context, context.CancellationToken])!;
                await task;
                result = task.GetType().GetProperty(nameof(Task<object>.Result))!.GetValue(task);
            }
            catch (System.Reflection.TargetInvocationException exception) when (exception.InnerException is not null)
            {
                throw exception.InnerException;
            }

            await context.FlushAsync(CancellationToken.None);
            var resultJson = JsonSerializer.Serialize(result, definition.ResultType, serializerOptions);
            await context.AppendTerminalAsync(DurableOperationEventTypes.Succeeded, new { operationId }, CancellationToken.None);
            await store.CompleteAsync(operationId, resultJson, DateTimeOffset.UtcNow, CancellationToken.None);
            await context.NotifyAsync();
        }
        catch (OperationCanceledException) when (context.IsBusinessCancellationRequested)
        {
            await TryCancelExternalAsync(scope.ServiceProvider, definition, operation, context);
            await context.FlushAsync(CancellationToken.None);
            await context.AppendTerminalAsync(DurableOperationEventTypes.Cancelled, new { operationId }, CancellationToken.None);
            await store.CancelAsync(operationId, DateTimeOffset.UtcNow, CancellationToken.None);
            await context.NotifyAsync();
        }
        catch (OperationCanceledException)
        {
            await store.RequeueAsync(operationId, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            await context.FlushAsync(CancellationToken.None);
            await context.AppendTerminalAsync(
                DurableOperationEventTypes.Failed,
                new { operationId, code = "operation_failed", message = exception.Message },
                CancellationToken.None);
            await store.FailAsync(operationId, "operation_failed", exception.Message, DateTimeOffset.UtcNow, CancellationToken.None);
            await context.NotifyAsync();
        }
        finally
        {
            await context.DisposeAsync();
        }
    }

    private async Task TryCancelExternalAsync(
        IServiceProvider services,
        DurableOperationDefinition definition,
        DurableOperationRecord operation,
        DurableOperationExecutionContext context)
    {
        var cancellationType = typeof(IDurableOperationCancellationHandler<>).MakeGenericType(definition.InputType);
        var handler = services.GetService(cancellationType);
        if (handler is null)
            return;
        var input = JsonSerializer.Deserialize(operation.InputJson, definition.InputType, serializerOptions)!;
        var method = cancellationType.GetMethod(nameof(IDurableOperationCancellationHandler<object>.CancelExternalAsync))!;
        try
        {
            var task = (Task)method.Invoke(handler, [input, context, CancellationToken.None])!;
            await task;
        }
        catch (System.Reflection.TargetInvocationException exception) when (exception.InnerException is not null)
        {
            throw exception.InnerException;
        }
    }
}

internal sealed class DurableOperationExecutionContext : IDurableOperationContext, IAsyncDisposable
{
    private readonly DurableOperationRecord operation;
    private readonly IDurableOperationStore store;
    private readonly IOperationLiveNotifier notifier;
    private readonly JsonSerializerOptions serializerOptions;
    private readonly DurableOperationServerOptions options;
    private readonly Channel<BufferedOperationEvent> events;
    private readonly CancellationTokenSource cancellation = new();
    private Task? writerTask;
    private Task? monitorTask;

    public DurableOperationExecutionContext(
        DurableOperationRecord operation,
        IDurableOperationStore store,
        IOperationLiveNotifier notifier,
        JsonSerializerOptions serializerOptions,
        DurableOperationServerOptions options)
    {
        this.operation = operation;
        this.store = store;
        this.notifier = notifier;
        this.serializerOptions = serializerOptions;
        this.options = options;
        events = Channel.CreateBounded<BufferedOperationEvent>(new BoundedChannelOptions(options.EventBufferCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    }

    public Guid OperationId => operation.Id;
    public bool IsCancellationRequested => cancellation.IsCancellationRequested;
    internal bool IsBusinessCancellationRequested => operation.Status == DurableOperationStatus.CancellationRequested;
    internal CancellationToken CancellationToken => cancellation.Token;

    internal Task StartAsync(CancellationToken hostCancellation)
    {
        writerTask = WriteEventsAsync();
        monitorTask = MonitorCancellationAsync(hostCancellation);
        return Task.CompletedTask;
    }

    public async ValueTask PublishAsync<TEvent>(string eventType, TEvent payload, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        var pending = new PendingOperationEvent(
            Guid.NewGuid(),
            eventType,
            JsonSerializer.SerializeToElement(payload, serializerOptions),
            DateTimeOffset.UtcNow);
        await events.Writer.WriteAsync(new BufferedOperationEvent(pending, null, null), cancellationToken);
    }

    public async ValueTask PublishAndSaveCheckpointAsync<TEvent, TCheckpoint>(
        string eventType,
        TEvent payload,
        TCheckpoint checkpoint,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventType);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingOperationEvent(
            Guid.NewGuid(), eventType, JsonSerializer.SerializeToElement(payload, serializerOptions), DateTimeOffset.UtcNow);
        var checkpointJson = JsonSerializer.Serialize(checkpoint, serializerOptions);
        await events.Writer.WriteAsync(new BufferedOperationEvent(pending, checkpointJson, completion), cancellationToken);
        await completion.Task.WaitAsync(cancellationToken);
    }

    public async Task ReportProgressAsync(decimal? progress, string? message = null, CancellationToken cancellationToken = default)
    {
        if (progress is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(progress), "Progress must be between 0 and 100.");
        await store.UpdateProgressAsync(operation.Id, progress, message, cancellationToken);
        await PublishAsync(DurableOperationEventTypes.Progress, new { progress, message }, cancellationToken);
    }

    public Task SaveCheckpointAsync<TCheckpoint>(TCheckpoint checkpoint, CancellationToken cancellationToken = default)
        => store.SaveCheckpointAsync(operation.Id, JsonSerializer.Serialize(checkpoint, serializerOptions), cancellationToken);

    public async Task<TCheckpoint?> GetCheckpointAsync<TCheckpoint>(CancellationToken cancellationToken = default)
    {
        var current = await store.GetAsync(operation.Id, cancellationToken);
        return string.IsNullOrWhiteSpace(current?.CheckpointJson)
            ? default
            : JsonSerializer.Deserialize<TCheckpoint>(current.CheckpointJson, serializerOptions);
    }

    internal async Task AppendTerminalAsync<TEvent>(string eventType, TEvent payload, CancellationToken cancellationToken)
    {
        var pending = new PendingOperationEvent(
            Guid.NewGuid(), eventType, JsonSerializer.SerializeToElement(payload, serializerOptions), DateTimeOffset.UtcNow);
        await store.AppendEventsAsync(operation.Id, [pending], cancellationToken);
    }

    internal ValueTask NotifyAsync() => notifier.PublishAsync(operation.Id);

    internal async Task FlushAsync(CancellationToken cancellationToken)
    {
        events.Writer.TryComplete();
        if (writerTask is not null)
            await writerTask.WaitAsync(cancellationToken);
    }

    private async Task WriteEventsAsync()
    {
        var batch = new List<BufferedOperationEvent>(options.EventBatchSize);
        await foreach (var item in events.Reader.ReadAllAsync())
        {
            batch.Add(item);
            while (batch.Count < options.EventBatchSize && events.Reader.TryRead(out var additional))
                batch.Add(additional);
            var pending = batch.Select(value => value.Event).ToArray();
            var checkpoint = batch.LastOrDefault(value => value.CheckpointJson is not null)?.CheckpointJson;
            try
            {
                if (checkpoint is null)
                    await store.AppendEventsAsync(operation.Id, pending, CancellationToken.None);
                else
                    await store.AppendEventsAndSaveCheckpointAsync(operation.Id, pending, checkpoint, CancellationToken.None);
                foreach (var buffered in batch)
                    buffered.Completion?.TrySetResult();
            }
            catch (Exception exception)
            {
                foreach (var buffered in batch)
                    buffered.Completion?.TrySetException(exception);
                throw;
            }
            batch.Clear();
            await notifier.PublishAsync(operation.Id);
        }
    }

    private async Task MonitorCancellationAsync(CancellationToken hostCancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(hostCancellation, cancellation.Token);
        var monitorCancellation = linked.Token;
        using var timer = new PeriodicTimer(options.RunnerHeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(monitorCancellation))
            {
                var current = await store.GetAsync(operation.Id, monitorCancellation);
                if (current?.Status == DurableOperationStatus.CancellationRequested)
                {
                    operation.Status = DurableOperationStatus.CancellationRequested;
                    cancellation.Cancel();
                    return;
                }
                await store.HeartbeatAsync(operation.Id, DateTimeOffset.UtcNow, monitorCancellation);
            }
        }
        catch (OperationCanceledException)
        {
            cancellation.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        cancellation.Cancel();
        events.Writer.TryComplete();
        if (writerTask is not null)
            await writerTask;
        if (monitorTask is not null)
        {
            try { await monitorTask; }
            catch (OperationCanceledException) { }
        }
        cancellation.Dispose();
    }

    private sealed record BufferedOperationEvent(
        PendingOperationEvent Event,
        string? CheckpointJson,
        TaskCompletionSource? Completion);
}
