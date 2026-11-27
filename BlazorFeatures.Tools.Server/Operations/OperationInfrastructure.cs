using BlazorFeatures.Abstractions.Options;
using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;

namespace BlazorFeatures.Tools.Server.Operations;

public sealed class DurableOperationRecord
{
    public Guid Id { get; set; }
    public required string OperationType { get; set; }
    public int OperationVersion { get; set; }
    public string? OwnerId { get; set; }
    public string? TenantId { get; set; }
    public DurableOperationStatus Status { get; set; }
    public required string InputJson { get; set; }
    public string? ResultJson { get; set; }
    public decimal? Progress { get; set; }
    public string? StatusMessage { get; set; }
    public string Scheduler { get; set; } = string.Empty;
    public string? SchedulerJobId { get; set; }
    public string Queue { get; set; } = "operations";
    public string? CheckpointJson { get; set; }
    public int Attempt { get; set; } = 1;
    public string? IdempotencyKey { get; set; }
    public DateTimeOffset? CancellationRequestedAtUtc { get; set; }
    public string? CancellationReason { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? ScheduledAtUtc { get; set; }
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset? LastHeartbeatAtUtc { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public Guid? PreviousOperationId { get; set; }
    public long Version { get; set; }
}

public sealed record PendingOperationEvent(
    Guid EventId,
    string EventType,
    JsonElement Data,
    DateTimeOffset CreatedAtUtc);

public sealed record OperationListQuery(
    string? OwnerId,
    string? TenantId,
    string? OperationType,
    bool ActiveOnly,
    int PageSize,
    string? Cursor);

public interface IDurableOperationStore
{
    Task<DurableOperationRecord> CreateAsync(DurableOperationRecord operation, CancellationToken cancellationToken = default);
    Task<DurableOperationRecord?> FindByIdempotencyKeyAsync(string operationType, string? ownerId, string? tenantId, string idempotencyKey, CancellationToken cancellationToken = default);
    Task<DurableOperationRecord?> GetAsync(Guid operationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DurableOperationRecord>> ListAsync(OperationListQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DurableOperationRecord>> ListPendingAsync(int limit, CancellationToken cancellationToken = default);
    Task<bool> MarkScheduledAsync(Guid operationId, string scheduler, string schedulerJobId, DateTimeOffset scheduledAtUtc, CancellationToken cancellationToken = default);
    Task<bool> TryStartAsync(Guid operationId, DateTimeOffset startedAtUtc, CancellationToken cancellationToken = default);
    Task RequeueAsync(Guid operationId, CancellationToken cancellationToken = default);
    Task HeartbeatAsync(Guid operationId, DateTimeOffset heartbeatAtUtc, CancellationToken cancellationToken = default);
    Task UpdateProgressAsync(Guid operationId, decimal? progress, string? message, CancellationToken cancellationToken = default);
    Task SaveCheckpointAsync(Guid operationId, string? checkpointJson, CancellationToken cancellationToken = default);
    Task<bool> RequestCancellationAsync(Guid operationId, string? reason, DateTimeOffset requestedAtUtc, CancellationToken cancellationToken = default);
    Task CompleteAsync(Guid operationId, string? resultJson, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default);
    Task CancelAsync(Guid operationId, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default);
    Task FailAsync(Guid operationId, string code, string message, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DurableOperationEvent>> AppendEventsAsync(Guid operationId, IReadOnlyList<PendingOperationEvent> events, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<DurableOperationEvent>> AppendEventsAndSaveCheckpointAsync(Guid operationId, IReadOnlyList<PendingOperationEvent> events, string checkpointJson, CancellationToken cancellationToken = default);
    Task<DurableOperationEventPage> ReadEventsAsync(Guid operationId, long after, int limit, CancellationToken cancellationToken = default);
    Task<long?> GetLastEventIdAsync(Guid operationId, CancellationToken cancellationToken = default);
}

public interface IOperationScheduler
{
    string Name { get; }
    Task<string> ScheduleAsync(Guid operationId, string queue, CancellationToken cancellationToken = default);
    Task RequestCancellationAsync(string schedulerJobId, CancellationToken cancellationToken = default);
}

public interface IOperationLiveNotifier
{
    ValueTask<long> GetVersionAsync(Guid operationId);
    ValueTask PublishAsync(Guid operationId);
    Task WaitForChangeAsync(Guid operationId, long observedVersion, CancellationToken cancellationToken);
}

public sealed class OperationLiveNotifier : IOperationLiveNotifier
{
    private readonly ConcurrentDictionary<Guid, Signal> signals = new();

    public ValueTask<long> GetVersionAsync(Guid operationId)
        => ValueTask.FromResult(signals.GetOrAdd(operationId, static _ => new()).Version);

    public ValueTask PublishAsync(Guid operationId)
    {
        signals.GetOrAdd(operationId, static _ => new()).Pulse();
        return ValueTask.CompletedTask;
    }

    public Task WaitForChangeAsync(Guid operationId, long observedVersion, CancellationToken cancellationToken)
        => signals.GetOrAdd(operationId, static _ => new()).WaitAsync(observedVersion, cancellationToken);

    private sealed class Signal
    {
        private readonly object gate = new();
        private TaskCompletionSource next = NewSource();
        private long version;

        public long Version => Volatile.Read(ref version);

        public void Pulse()
        {
            TaskCompletionSource source;
            lock (gate)
            {
                Interlocked.Increment(ref version);
                source = next;
                next = NewSource();
            }
            source.TrySetResult();
        }

        public Task WaitAsync(long observedVersion, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                if (version != observedVersion)
                    return Task.CompletedTask;
                return next.Task.WaitAsync(cancellationToken);
            }
        }

        private static TaskCompletionSource NewSource()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public interface IOperationAuthorizationService
{
    ValueTask<bool> CanStartAsync(ClaimsPrincipal user, string operationType, CancellationToken cancellationToken = default);
    ValueTask<bool> CanViewAsync(ClaimsPrincipal user, DurableOperationRecord operation, CancellationToken cancellationToken = default);
    ValueTask<bool> CanCancelAsync(ClaimsPrincipal user, DurableOperationRecord operation, CancellationToken cancellationToken = default);
    ValueTask<bool> CanRetryAsync(ClaimsPrincipal user, DurableOperationRecord operation, CancellationToken cancellationToken = default);
}

public sealed class OwnerOperationAuthorizationService : IOperationAuthorizationService
{
    public ValueTask<bool> CanStartAsync(ClaimsPrincipal user, string operationType, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(user.Identity?.IsAuthenticated == true);

    public ValueTask<bool> CanViewAsync(ClaimsPrincipal user, DurableOperationRecord operation, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(IsOwner(user, operation));

    public ValueTask<bool> CanCancelAsync(ClaimsPrincipal user, DurableOperationRecord operation, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(IsOwner(user, operation));

    public ValueTask<bool> CanRetryAsync(ClaimsPrincipal user, DurableOperationRecord operation, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(IsOwner(user, operation));

    private static bool IsOwner(ClaimsPrincipal user, DurableOperationRecord operation)
    {
        if (user.Identity?.IsAuthenticated != true)
            return false;
        var subject = user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value;
        return !string.IsNullOrWhiteSpace(subject)
            && string.Equals(subject, operation.OwnerId, StringComparison.Ordinal);
    }
}

public sealed class DurableOperationServerOptions : IFeatureOptions
{
    public string RoutePrefix { get; set; } = DurableOperationProtocol.DefaultRoutePrefix;
    public string OwnerClaimType { get; set; } = ClaimTypes.NameIdentifier;
    public string? TenantClaimType { get; set; }
    public int EventPageSize { get; set; } = 200;
    public int MaximumEventPageSize { get; set; } = 1000;
    public int EventBufferCapacity { get; set; } = 512;
    public int EventBatchSize { get; set; } = 50;
    public TimeSpan HeartbeatInterval { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan RunnerHeartbeatInterval { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan RecoveryInterval { get; set; } = TimeSpan.FromSeconds(30);
}
