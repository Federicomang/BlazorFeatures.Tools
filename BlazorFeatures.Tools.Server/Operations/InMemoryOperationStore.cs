using System.Collections.Concurrent;

namespace BlazorFeatures.Tools.Server.Operations;

public sealed class InMemoryDurableOperationStore : IDurableOperationStore
{
    private readonly object gate = new();
    private readonly Dictionary<Guid, DurableOperationRecord> operations = [];
    private readonly Dictionary<Guid, List<DurableOperationEvent>> events = [];
    private long sequence;

    public Task<DurableOperationRecord> CreateAsync(DurableOperationRecord operation, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (operations.ContainsKey(operation.Id))
                throw new InvalidOperationException($"Operation '{operation.Id}' already exists.");
            if (!string.IsNullOrWhiteSpace(operation.IdempotencyKey)
                && operations.Values.Any(existing =>
                    string.Equals(existing.OperationType, operation.OperationType, StringComparison.OrdinalIgnoreCase)
                    && existing.OwnerId == operation.OwnerId
                    && existing.TenantId == operation.TenantId
                    && existing.IdempotencyKey == operation.IdempotencyKey))
            {
                throw new InvalidOperationException("The operation idempotency key already exists.");
            }
            operations.Add(operation.Id, Clone(operation));
            events.Add(operation.Id, []);
            return Task.FromResult(Clone(operation));
        }
    }

    public Task<DurableOperationRecord?> FindByIdempotencyKeyAsync(string operationType, string? ownerId, string? tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var operation = operations.Values.FirstOrDefault(candidate =>
                string.Equals(candidate.OperationType, operationType, StringComparison.OrdinalIgnoreCase)
                && candidate.OwnerId == ownerId
                && candidate.TenantId == tenantId
                && candidate.IdempotencyKey == idempotencyKey);
            return Task.FromResult(operation is null ? null : Clone(operation));
        }
    }

    public Task<DurableOperationRecord?> GetAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        lock (gate)
            return Task.FromResult(operations.TryGetValue(operationId, out var value) ? Clone(value) : null);
    }

    public Task<IReadOnlyList<DurableOperationRecord>> ListAsync(OperationListQuery query, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            var result = operations.Values
                .Where(value => query.OwnerId is null || value.OwnerId == query.OwnerId)
                .Where(value => query.TenantId is null || value.TenantId == query.TenantId)
                .Where(value => query.OperationType is null || string.Equals(value.OperationType, query.OperationType, StringComparison.OrdinalIgnoreCase))
                .Where(value => !query.ActiveOnly || value.Status.IsActive())
                .OrderByDescending(value => value.CreatedAtUtc)
                .ThenByDescending(value => value.Id)
                .Take(query.PageSize)
                .Select(Clone)
                .ToArray();
            return Task.FromResult<IReadOnlyList<DurableOperationRecord>>(result);
        }
    }

    public Task<IReadOnlyList<DurableOperationRecord>> ListPendingAsync(int limit, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            return Task.FromResult<IReadOnlyList<DurableOperationRecord>>(operations.Values
                .Where(value => value.Status == DurableOperationStatus.Pending)
                .OrderBy(value => value.CreatedAtUtc)
                .Take(limit)
                .Select(Clone)
                .ToArray());
        }
    }

    public Task<bool> MarkScheduledAsync(Guid operationId, string scheduler, string schedulerJobId, DateTimeOffset scheduledAtUtc, CancellationToken cancellationToken = default)
        => Mutate(operationId, value =>
        {
            if (value.Status != DurableOperationStatus.Pending)
                return false;
            value.Status = DurableOperationStatus.Scheduled;
            value.Scheduler = scheduler;
            value.SchedulerJobId = schedulerJobId;
            value.ScheduledAtUtc = scheduledAtUtc;
            return true;
        });

    public Task<bool> TryStartAsync(Guid operationId, DateTimeOffset startedAtUtc, CancellationToken cancellationToken = default)
        => Mutate(operationId, value =>
        {
            if (value.Status is not (DurableOperationStatus.Scheduled or DurableOperationStatus.Pending))
                return false;
            value.Status = DurableOperationStatus.Running;
            value.StartedAtUtc ??= startedAtUtc;
            value.LastHeartbeatAtUtc = startedAtUtc;
            return true;
        });

    public Task HeartbeatAsync(Guid operationId, DateTimeOffset heartbeatAtUtc, CancellationToken cancellationToken = default)
        => MutateVoid(operationId, value => value.LastHeartbeatAtUtc = heartbeatAtUtc);

    public Task RequeueAsync(Guid operationId, CancellationToken cancellationToken = default)
        => MutateVoid(operationId, value =>
        {
            if (value.Status == DurableOperationStatus.Running)
            {
                value.Status = DurableOperationStatus.Pending;
                value.SchedulerJobId = null;
                value.ScheduledAtUtc = null;
                value.LastHeartbeatAtUtc = null;
            }
        });

    public Task UpdateProgressAsync(Guid operationId, decimal? progress, string? message, CancellationToken cancellationToken = default)
        => MutateVoid(operationId, value => { value.Progress = progress; value.StatusMessage = message; });

    public Task SaveCheckpointAsync(Guid operationId, string? checkpointJson, CancellationToken cancellationToken = default)
        => MutateVoid(operationId, value => value.CheckpointJson = checkpointJson);

    public Task<bool> RequestCancellationAsync(Guid operationId, string? reason, DateTimeOffset requestedAtUtc, CancellationToken cancellationToken = default)
        => Mutate(operationId, value =>
        {
            if (value.Status.IsTerminal())
                return false;
            value.Status = DurableOperationStatus.CancellationRequested;
            value.CancellationReason = reason;
            value.CancellationRequestedAtUtc ??= requestedAtUtc;
            return true;
        });

    public Task CompleteAsync(Guid operationId, string? resultJson, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default)
        => MutateVoid(operationId, value => { value.Status = DurableOperationStatus.Succeeded; value.ResultJson = resultJson; value.Progress = 100; value.CompletedAtUtc = completedAtUtc; });

    public Task CancelAsync(Guid operationId, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default)
        => MutateVoid(operationId, value => { value.Status = DurableOperationStatus.Cancelled; value.CompletedAtUtc = completedAtUtc; });

    public Task FailAsync(Guid operationId, string code, string message, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default)
        => MutateVoid(operationId, value => { value.Status = DurableOperationStatus.Failed; value.FailureCode = code; value.FailureMessage = message; value.CompletedAtUtc = completedAtUtc; });

    public Task<IReadOnlyList<DurableOperationEvent>> AppendEventsAsync(Guid operationId, IReadOnlyList<PendingOperationEvent> pendingEvents, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (!events.TryGetValue(operationId, out var target))
                throw new KeyNotFoundException($"Operation '{operationId}' does not exist.");
            var appended = pendingEvents.Select(item => new DurableOperationEvent
            {
                Id = Interlocked.Increment(ref sequence),
                EventId = item.EventId,
                OperationId = operationId,
                EventType = item.EventType,
                Data = item.Data.Clone(),
                CreatedAtUtc = item.CreatedAtUtc
            }).ToArray();
            target.AddRange(appended);
            return Task.FromResult<IReadOnlyList<DurableOperationEvent>>(appended);
        }
    }

    public Task<IReadOnlyList<DurableOperationEvent>> AppendEventsAndSaveCheckpointAsync(Guid operationId, IReadOnlyList<PendingOperationEvent> pendingEvents, string checkpointJson, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (!operations.TryGetValue(operationId, out var operation))
                throw new KeyNotFoundException($"Operation '{operationId}' does not exist.");
            operation.CheckpointJson = checkpointJson;
            operation.Version++;
            return AppendEventsAsync(operationId, pendingEvents, cancellationToken);
        }
    }

    public Task<DurableOperationEventPage> ReadEventsAsync(Guid operationId, long after, int limit, CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            if (!events.TryGetValue(operationId, out var source))
                throw new KeyNotFoundException($"Operation '{operationId}' does not exist.");
            var candidates = source.Where(value => value.Id > after).OrderBy(value => value.Id).Take(limit + 1).ToArray();
            var hasMore = candidates.Length > limit;
            var items = candidates.Take(limit).ToArray();
            return Task.FromResult(new DurableOperationEventPage
            {
                Items = items,
                LastEventId = items.LastOrDefault()?.Id,
                HasMore = hasMore
            });
        }
    }

    public Task<long?> GetLastEventIdAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        lock (gate)
            return Task.FromResult(events.TryGetValue(operationId, out var source) ? source.LastOrDefault()?.Id : null);
    }

    private Task<bool> Mutate(Guid id, Func<DurableOperationRecord, bool> action)
    {
        lock (gate)
        {
            if (!operations.TryGetValue(id, out var value))
                return Task.FromResult(false);
            var result = action(value);
            if (result) value.Version++;
            return Task.FromResult(result);
        }
    }

    private Task MutateVoid(Guid id, Action<DurableOperationRecord> action)
    {
        lock (gate)
        {
            if (!operations.TryGetValue(id, out var value))
                throw new KeyNotFoundException($"Operation '{id}' does not exist.");
            action(value);
            value.Version++;
            return Task.CompletedTask;
        }
    }

    private static DurableOperationRecord Clone(DurableOperationRecord value)
        => new()
        {
            Id = value.Id, OperationType = value.OperationType, OperationVersion = value.OperationVersion,
            OwnerId = value.OwnerId, TenantId = value.TenantId, Status = value.Status, InputJson = value.InputJson,
            ResultJson = value.ResultJson, Progress = value.Progress, StatusMessage = value.StatusMessage,
            Scheduler = value.Scheduler, SchedulerJobId = value.SchedulerJobId, Queue = value.Queue,
            CheckpointJson = value.CheckpointJson, Attempt = value.Attempt, IdempotencyKey = value.IdempotencyKey,
            CancellationRequestedAtUtc = value.CancellationRequestedAtUtc, CancellationReason = value.CancellationReason,
            CreatedAtUtc = value.CreatedAtUtc, ScheduledAtUtc = value.ScheduledAtUtc, StartedAtUtc = value.StartedAtUtc,
            CompletedAtUtc = value.CompletedAtUtc, LastHeartbeatAtUtc = value.LastHeartbeatAtUtc,
            FailureCode = value.FailureCode, FailureMessage = value.FailureMessage,
            PreviousOperationId = value.PreviousOperationId, Version = value.Version
        };
}
