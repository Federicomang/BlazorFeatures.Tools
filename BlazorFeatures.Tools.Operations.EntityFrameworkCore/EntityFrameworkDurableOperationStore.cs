using BlazorFeatures.Tools.Server.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;

namespace BlazorFeatures.Tools.Operations.EntityFrameworkCore;

public sealed class EntityFrameworkDurableOperationStore<TContext>(IDbContextFactory<TContext> contextFactory) : IDurableOperationStore
    where TContext : DbContext
{
    public async Task<DurableOperationRecord> CreateAsync(DurableOperationRecord operation, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        context.Set<DurableOperationEntity>().Add(ToEntity(operation));
        await context.SaveChangesAsync(cancellationToken);
        return operation;
    }

    public async Task<DurableOperationRecord?> FindByIdempotencyKeyAsync(string operationType, string? ownerId, string? tenantId, string idempotencyKey, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var uniqueKey = CreateIdempotencyUniqueKey(operationType, ownerId, tenantId, idempotencyKey);
        var value = await context.Set<DurableOperationEntity>().AsNoTracking()
            .FirstOrDefaultAsync(candidate => candidate.IdempotencyUniqueKey == uniqueKey, cancellationToken);
        return value is null ? null : ToRecord(value);
    }

    public async Task<DurableOperationRecord?> GetAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var value = await context.Set<DurableOperationEntity>().AsNoTracking().FirstOrDefaultAsync(candidate => candidate.Id == operationId, cancellationToken);
        return value is null ? null : ToRecord(value);
    }

    public async Task<IReadOnlyList<DurableOperationRecord>> ListAsync(OperationListQuery query, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var source = context.Set<DurableOperationEntity>().AsNoTracking().AsQueryable();
        if (query.OwnerId is not null) source = source.Where(value => value.OwnerId == query.OwnerId);
        if (query.TenantId is not null) source = source.Where(value => value.TenantId == query.TenantId);
        if (query.OperationType is not null) source = source.Where(value => value.OperationType == query.OperationType);
        if (query.ActiveOnly) source = source.Where(value => value.Status != DurableOperationStatus.Cancelled && value.Status != DurableOperationStatus.Succeeded && value.Status != DurableOperationStatus.Failed);
        var values = await source.OrderByDescending(value => value.CreatedAtUtc).ThenByDescending(value => value.Id)
            .Take(query.PageSize).ToListAsync(cancellationToken);
        return values.Select(ToRecord).ToArray();
    }

    public async Task<IReadOnlyList<DurableOperationRecord>> ListPendingAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var values = await context.Set<DurableOperationEntity>().AsNoTracking()
            .Where(value => value.Status == DurableOperationStatus.Pending)
            .OrderBy(value => value.CreatedAtUtc).Take(limit)
            .ToListAsync(cancellationToken);
        return values.Select(ToRecord).ToArray();
    }

    public async Task<bool> MarkScheduledAsync(Guid operationId, string scheduler, string schedulerJobId, DateTimeOffset scheduledAtUtc, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<DurableOperationEntity>()
            .Where(value => value.Id == operationId && value.Status == DurableOperationStatus.Pending)
            .ExecuteUpdateAsync(update => update
                .SetProperty(value => value.Status, DurableOperationStatus.Scheduled)
                .SetProperty(value => value.Scheduler, scheduler)
                .SetProperty(value => value.SchedulerJobId, schedulerJobId)
                .SetProperty(value => value.ScheduledAtUtc, scheduledAtUtc)
                .SetProperty(value => value.Version, value => value.Version + 1), cancellationToken) == 1;
    }

    public async Task<bool> TryStartAsync(Guid operationId, DateTimeOffset startedAtUtc, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<DurableOperationEntity>()
            .Where(value => value.Id == operationId && (value.Status == DurableOperationStatus.Scheduled || value.Status == DurableOperationStatus.Pending))
            .ExecuteUpdateAsync(update => update
                .SetProperty(value => value.Status, DurableOperationStatus.Running)
                .SetProperty(value => value.StartedAtUtc, startedAtUtc)
                .SetProperty(value => value.LastHeartbeatAtUtc, startedAtUtc)
                .SetProperty(value => value.Version, value => value.Version + 1), cancellationToken) == 1;
    }

    public Task HeartbeatAsync(Guid operationId, DateTimeOffset heartbeatAtUtc, CancellationToken cancellationToken = default)
        => UpdateAsync(operationId, value => value.LastHeartbeatAtUtc = heartbeatAtUtc, cancellationToken);

    public Task RequeueAsync(Guid operationId, CancellationToken cancellationToken = default)
        => UpdateAsync(operationId, value =>
        {
            if (value.Status == DurableOperationStatus.Running)
            {
                value.Status = DurableOperationStatus.Pending;
                value.SchedulerJobId = null;
                value.ScheduledAtUtc = null;
                value.LastHeartbeatAtUtc = null;
            }
        }, cancellationToken);

    public Task UpdateProgressAsync(Guid operationId, decimal? progress, string? message, CancellationToken cancellationToken = default)
        => UpdateAsync(operationId, value => { value.Progress = progress; value.StatusMessage = message; }, cancellationToken);

    public Task SaveCheckpointAsync(Guid operationId, string? checkpointJson, CancellationToken cancellationToken = default)
        => UpdateAsync(operationId, value => value.CheckpointJson = checkpointJson, cancellationToken);

    public async Task<bool> RequestCancellationAsync(Guid operationId, string? reason, DateTimeOffset requestedAtUtc, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<DurableOperationEntity>()
            .Where(value => value.Id == operationId && value.Status != DurableOperationStatus.Cancelled && value.Status != DurableOperationStatus.Succeeded && value.Status != DurableOperationStatus.Failed)
            .ExecuteUpdateAsync(update => update
                .SetProperty(value => value.Status, DurableOperationStatus.CancellationRequested)
                .SetProperty(value => value.CancellationReason, reason)
                .SetProperty(value => value.CancellationRequestedAtUtc, requestedAtUtc)
                .SetProperty(value => value.Version, value => value.Version + 1), cancellationToken) == 1;
    }

    public Task CompleteAsync(Guid operationId, string? resultJson, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default)
        => UpdateAsync(operationId, value => { value.Status = DurableOperationStatus.Succeeded; value.ResultJson = resultJson; value.Progress = 100; value.CompletedAtUtc = completedAtUtc; }, cancellationToken);

    public Task CancelAsync(Guid operationId, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default)
        => UpdateAsync(operationId, value => { value.Status = DurableOperationStatus.Cancelled; value.CompletedAtUtc = completedAtUtc; }, cancellationToken);

    public Task FailAsync(Guid operationId, string code, string message, DateTimeOffset completedAtUtc, CancellationToken cancellationToken = default)
        => UpdateAsync(operationId, value => { value.Status = DurableOperationStatus.Failed; value.FailureCode = code; value.FailureMessage = message; value.CompletedAtUtc = completedAtUtc; }, cancellationToken);

    public async Task<IReadOnlyList<DurableOperationEvent>> AppendEventsAsync(Guid operationId, IReadOnlyList<PendingOperationEvent> events, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0) return [];
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = events.Select(value => new DurableOperationEventEntity
        {
            EventId = value.EventId, OperationId = operationId, EventType = value.EventType,
            PayloadJson = value.Data.GetRawText(), CreatedAtUtc = value.CreatedAtUtc
        }).ToArray();
        context.Set<DurableOperationEventEntity>().AddRange(entities);
        await context.SaveChangesAsync(cancellationToken);
        return entities.Select(ToContract).ToArray();
    }

    public async Task<IReadOnlyList<DurableOperationEvent>> AppendEventsAndSaveCheckpointAsync(Guid operationId, IReadOnlyList<PendingOperationEvent> events, string checkpointJson, CancellationToken cancellationToken = default)
    {
        if (events.Count == 0) return [];
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var operation = await context.Set<DurableOperationEntity>().FirstOrDefaultAsync(value => value.Id == operationId, cancellationToken)
            ?? throw new KeyNotFoundException($"Operation '{operationId}' does not exist.");
        operation.CheckpointJson = checkpointJson;
        operation.Version++;
        var entities = events.Select(value => new DurableOperationEventEntity
        {
            EventId = value.EventId, OperationId = operationId, EventType = value.EventType,
            PayloadJson = value.Data.GetRawText(), CreatedAtUtc = value.CreatedAtUtc
        }).ToArray();
        context.Set<DurableOperationEventEntity>().AddRange(entities);
        await context.SaveChangesAsync(cancellationToken);
        return entities.Select(ToContract).ToArray();
    }

    public async Task<DurableOperationEventPage> ReadEventsAsync(Guid operationId, long after, int limit, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entities = await context.Set<DurableOperationEventEntity>().AsNoTracking()
            .Where(value => value.OperationId == operationId && value.Sequence > after)
            .OrderBy(value => value.Sequence).Take(limit + 1).ToListAsync(cancellationToken);
        var hasMore = entities.Count > limit;
        var items = entities.Take(limit).Select(ToContract).ToArray();
        return new DurableOperationEventPage { Items = items, LastEventId = items.LastOrDefault()?.Id, HasMore = hasMore };
    }

    public async Task<long?> GetLastEventIdAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Set<DurableOperationEventEntity>().AsNoTracking()
            .Where(value => value.OperationId == operationId).MaxAsync(value => (long?)value.Sequence, cancellationToken);
    }

    private async Task UpdateAsync(Guid operationId, Action<DurableOperationEntity> update, CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.Set<DurableOperationEntity>().FirstOrDefaultAsync(value => value.Id == operationId, cancellationToken)
            ?? throw new KeyNotFoundException($"Operation '{operationId}' does not exist.");
        update(entity);
        entity.Version++;
        await context.SaveChangesAsync(cancellationToken);
    }

    private static DurableOperationEvent ToContract(DurableOperationEventEntity value)
        => new() { Id = value.Sequence, EventId = value.EventId, OperationId = value.OperationId, EventType = value.EventType, Data = JsonSerializer.Deserialize<JsonElement>(value.PayloadJson), CreatedAtUtc = value.CreatedAtUtc };

    private static DurableOperationEntity ToEntity(DurableOperationRecord value)
        => new()
        {
            Id = value.Id, OperationType = value.OperationType, OperationVersion = value.OperationVersion, OwnerId = value.OwnerId,
            TenantId = value.TenantId, Status = value.Status, InputJson = value.InputJson, ResultJson = value.ResultJson,
            Progress = value.Progress, StatusMessage = value.StatusMessage, Scheduler = value.Scheduler,
            SchedulerJobId = value.SchedulerJobId, Queue = value.Queue, CheckpointJson = value.CheckpointJson,
            Attempt = value.Attempt, IdempotencyKey = value.IdempotencyKey,
            IdempotencyUniqueKey = value.IdempotencyKey is null
                ? Convert.ToHexString(SHA256.HashData(value.Id.ToByteArray()))
                : CreateIdempotencyUniqueKey(value.OperationType, value.OwnerId, value.TenantId, value.IdempotencyKey),
            CancellationRequestedAtUtc = value.CancellationRequestedAtUtc,
            CancellationReason = value.CancellationReason, CreatedAtUtc = value.CreatedAtUtc, ScheduledAtUtc = value.ScheduledAtUtc,
            StartedAtUtc = value.StartedAtUtc, CompletedAtUtc = value.CompletedAtUtc, LastHeartbeatAtUtc = value.LastHeartbeatAtUtc,
            FailureCode = value.FailureCode, FailureMessage = value.FailureMessage, PreviousOperationId = value.PreviousOperationId, Version = value.Version
        };

    private static DurableOperationRecord ToRecord(DurableOperationEntity value)
        => new()
        {
            Id = value.Id, OperationType = value.OperationType, OperationVersion = value.OperationVersion, OwnerId = value.OwnerId,
            TenantId = value.TenantId, Status = value.Status, InputJson = value.InputJson, ResultJson = value.ResultJson,
            Progress = value.Progress, StatusMessage = value.StatusMessage, Scheduler = value.Scheduler,
            SchedulerJobId = value.SchedulerJobId, Queue = value.Queue, CheckpointJson = value.CheckpointJson,
            Attempt = value.Attempt, IdempotencyKey = value.IdempotencyKey, CancellationRequestedAtUtc = value.CancellationRequestedAtUtc,
            CancellationReason = value.CancellationReason, CreatedAtUtc = value.CreatedAtUtc, ScheduledAtUtc = value.ScheduledAtUtc,
            StartedAtUtc = value.StartedAtUtc, CompletedAtUtc = value.CompletedAtUtc, LastHeartbeatAtUtc = value.LastHeartbeatAtUtc,
            FailureCode = value.FailureCode, FailureMessage = value.FailureMessage, PreviousOperationId = value.PreviousOperationId, Version = value.Version
        };

    private static string CreateIdempotencyUniqueKey(string operationType, string? ownerId, string? tenantId, string idempotencyKey)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\u001f', operationType, ownerId ?? string.Empty, tenantId ?? string.Empty, idempotencyKey))));
}

public static class EntityFrameworkDurableOperationServiceCollectionExtensions
{
    public static IServiceCollection AddEntityFrameworkDurableOperations<TContext>(this IServiceCollection services)
        where TContext : DbContext
        => services.AddEntityFrameworkDurableOperations(typeof(TContext), ServiceLifetime.Singleton);

    internal static IServiceCollection AddEntityFrameworkDurableOperations(
        this IServiceCollection services, Type contextType, ServiceLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(services);
        var storeType = typeof(EntityFrameworkDurableOperationStore<>).MakeGenericType(contextType);
        services.TryAdd(ServiceDescriptor.Describe(storeType, storeType, lifetime));
        services.Replace(ServiceDescriptor.Describe(typeof(IDurableOperationStore), provider =>
            provider.GetRequiredService(storeType), lifetime));
        return services;
    }
}
