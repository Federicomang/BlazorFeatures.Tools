using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Text.Json;

namespace BlazorFeatures.Tools.Server.Operations;

public interface IDurableOperationService
{
    Task<DurableOperationSnapshot> StartAsync(string operationType, JsonElement input, string? idempotencyKey, ClaimsPrincipal user, CancellationToken cancellationToken = default);
    Task<DurableOperationSnapshot?> GetAsync(Guid operationId, ClaimsPrincipal user, CancellationToken cancellationToken = default);
    Task<OperationListPage> ListAsync(string? operationType, bool activeOnly, int pageSize, string? cursor, ClaimsPrincipal user, CancellationToken cancellationToken = default);
    Task<DurableOperationEventPage?> GetEventsAsync(Guid operationId, long after, int limit, ClaimsPrincipal user, CancellationToken cancellationToken = default);
    Task<DurableOperationSnapshot?> CancelAsync(Guid operationId, string? reason, ClaimsPrincipal user, CancellationToken cancellationToken = default);
    Task<DurableOperationSnapshot?> RetryAsync(Guid operationId, ClaimsPrincipal user, CancellationToken cancellationToken = default);
    Task<DurableOperationResult?> GetResultAsync(Guid operationId, ClaimsPrincipal user, CancellationToken cancellationToken = default);
}

internal sealed class DurableOperationService(
    IDurableOperationStore store,
    IDurableOperationRegistry registry,
    IOperationScheduler scheduler,
    IOperationAuthorizationService authorization,
    IOperationLiveNotifier notifier,
    IOptions<DurableOperationServerOptions> options,
    IOptions<JsonSerializerOptions>? jsonOptions = null) : IDurableOperationService
{
    private readonly JsonSerializerOptions serializerOptions = jsonOptions?.Value ?? new(JsonSerializerDefaults.Web);

    public async Task<DurableOperationSnapshot> StartAsync(string operationType, JsonElement input, string? idempotencyKey, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var definition = registry.Get(operationType);
        if (!await authorization.CanStartAsync(user, operationType, cancellationToken))
            throw new UnauthorizedAccessException();
        _ = JsonSerializer.Deserialize(input, definition.InputType, serializerOptions)
            ?? throw new JsonException($"Input for operation '{operationType}' is invalid.");

        var ownerId = GetClaim(user, options.Value.OwnerClaimType);
        var tenantId = options.Value.TenantClaimType is null ? null : GetClaim(user, options.Value.TenantClaimType);
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existing = await store.FindByIdempotencyKeyAsync(operationType, ownerId, tenantId, idempotencyKey, cancellationToken);
            if (existing is not null)
                return await ToSnapshotAsync(existing, cancellationToken);
        }

        var operation = await store.CreateAsync(new DurableOperationRecord
        {
            Id = Guid.NewGuid(),
            OperationType = definition.OperationType,
            OperationVersion = definition.Version,
            OwnerId = ownerId,
            TenantId = tenantId,
            Status = DurableOperationStatus.Pending,
            InputJson = input.GetRawText(),
            Queue = definition.Queue,
            IdempotencyKey = idempotencyKey,
            CreatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);

        await ScheduleAsync(operation, cancellationToken);
        operation = await store.GetAsync(operation.Id, cancellationToken) ?? operation;
        return await ToSnapshotAsync(operation, cancellationToken);
    }

    public async Task<DurableOperationSnapshot?> GetAsync(Guid operationId, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var operation = await GetAuthorizedAsync(operationId, user, static (service, principal, value, token) => service.CanViewAsync(principal, value, token), cancellationToken);
        return operation is null ? null : await ToSnapshotAsync(operation, cancellationToken);
    }

    public async Task<OperationListPage> ListAsync(string? operationType, bool activeOnly, int pageSize, string? cursor, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var ownerId = GetClaim(user, options.Value.OwnerClaimType) ?? throw new UnauthorizedAccessException();
        var tenantId = options.Value.TenantClaimType is null ? null : GetClaim(user, options.Value.TenantClaimType);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var records = await store.ListAsync(new(ownerId, tenantId, operationType, activeOnly, pageSize, cursor), cancellationToken);
        var snapshots = new List<DurableOperationSnapshot>(records.Count);
        foreach (var record in records)
        {
            if (await authorization.CanViewAsync(user, record, cancellationToken))
                snapshots.Add(await ToSnapshotAsync(record, cancellationToken));
        }
        return new OperationListPage { Items = snapshots, NextCursor = null };
    }

    public async Task<DurableOperationEventPage?> GetEventsAsync(Guid operationId, long after, int limit, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var operation = await GetAuthorizedAsync(operationId, user, static (service, principal, value, token) => service.CanViewAsync(principal, value, token), cancellationToken);
        if (operation is null)
            return null;
        limit = Math.Clamp(limit, 1, options.Value.MaximumEventPageSize);
        return await store.ReadEventsAsync(operationId, after, limit, cancellationToken);
    }

    public async Task<DurableOperationSnapshot?> CancelAsync(Guid operationId, string? reason, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var operation = await GetAuthorizedAsync(operationId, user, static (service, principal, value, token) => service.CanCancelAsync(principal, value, token), cancellationToken);
        if (operation is null)
            return null;
        if (operation.Status.IsTerminal())
            return await ToSnapshotAsync(operation, cancellationToken);
        var cancellationRequested = await store.RequestCancellationAsync(operationId, reason, DateTimeOffset.UtcNow, cancellationToken);
        if (!cancellationRequested)
        {
            operation = await store.GetAsync(operationId, cancellationToken) ?? operation;
            return await ToSnapshotAsync(operation, cancellationToken);
        }
        await store.AppendEventsAsync(operationId, [new PendingOperationEvent(Guid.NewGuid(), DurableOperationEventTypes.CancellationRequested, JsonSerializer.SerializeToElement(new { reason }, serializerOptions), DateTimeOffset.UtcNow)], cancellationToken);
        await notifier.PublishAsync(operationId);
        if (!string.IsNullOrWhiteSpace(operation.SchedulerJobId))
            await scheduler.RequestCancellationAsync(operation.SchedulerJobId, cancellationToken);
        if (operation.Status is DurableOperationStatus.Pending or DurableOperationStatus.Scheduled)
        {
            await store.AppendEventsAsync(operationId, [new PendingOperationEvent(Guid.NewGuid(), DurableOperationEventTypes.Cancelled, JsonSerializer.SerializeToElement(new { operationId }, serializerOptions), DateTimeOffset.UtcNow)], cancellationToken);
            await store.CancelAsync(operationId, DateTimeOffset.UtcNow, cancellationToken);
            await notifier.PublishAsync(operationId);
        }
        operation = await store.GetAsync(operationId, cancellationToken) ?? operation;
        return await ToSnapshotAsync(operation, cancellationToken);
    }

    public async Task<DurableOperationSnapshot?> RetryAsync(Guid operationId, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var source = await GetAuthorizedAsync(operationId, user, static (service, principal, value, token) => service.CanRetryAsync(principal, value, token), cancellationToken);
        if (source is null)
            return null;
        if (source.Status is not (DurableOperationStatus.Failed or DurableOperationStatus.Cancelled))
            throw new InvalidOperationException("Only failed or cancelled operations can be retried.");
        var retry = await store.CreateAsync(new DurableOperationRecord
        {
            Id = Guid.NewGuid(), OperationType = source.OperationType, OperationVersion = source.OperationVersion,
            OwnerId = source.OwnerId, TenantId = source.TenantId, Status = DurableOperationStatus.Pending,
            InputJson = source.InputJson, Queue = source.Queue, Attempt = source.Attempt + 1,
            PreviousOperationId = source.Id, CreatedAtUtc = DateTimeOffset.UtcNow
        }, cancellationToken);
        await ScheduleAsync(retry, cancellationToken);
        retry = await store.GetAsync(retry.Id, cancellationToken) ?? retry;
        return await ToSnapshotAsync(retry, cancellationToken);
    }

    public async Task<DurableOperationResult?> GetResultAsync(Guid operationId, ClaimsPrincipal user, CancellationToken cancellationToken = default)
    {
        var operation = await GetAuthorizedAsync(operationId, user, static (service, principal, value, token) => service.CanViewAsync(principal, value, token), cancellationToken);
        if (operation is null)
            return null;
        if (operation.Status != DurableOperationStatus.Succeeded || string.IsNullOrWhiteSpace(operation.ResultJson))
            throw new InvalidOperationException("The operation has not completed successfully.");
        return new DurableOperationResult { OperationId = operationId, Value = JsonSerializer.Deserialize<JsonElement>(operation.ResultJson, serializerOptions) };
    }

    private async Task ScheduleAsync(DurableOperationRecord operation, CancellationToken cancellationToken)
    {
        var schedulerJobId = await scheduler.ScheduleAsync(operation.Id, operation.Queue, cancellationToken);
        await store.MarkScheduledAsync(operation.Id, scheduler.Name, schedulerJobId, DateTimeOffset.UtcNow, cancellationToken);
        await store.AppendEventsAsync(operation.Id, [new PendingOperationEvent(Guid.NewGuid(), DurableOperationEventTypes.Scheduled, JsonSerializer.SerializeToElement(new { scheduler = scheduler.Name, schedulerJobId }, serializerOptions), DateTimeOffset.UtcNow)], cancellationToken);
        await notifier.PublishAsync(operation.Id);
    }

    private async Task<DurableOperationRecord?> GetAuthorizedAsync(
        Guid operationId,
        ClaimsPrincipal user,
        Func<IOperationAuthorizationService, ClaimsPrincipal, DurableOperationRecord, CancellationToken, ValueTask<bool>> authorize,
        CancellationToken cancellationToken)
    {
        var operation = await store.GetAsync(operationId, cancellationToken);
        if (operation is null || !await authorize(authorization, user, operation, cancellationToken))
            return null;
        return operation;
    }

    private async Task<DurableOperationSnapshot> ToSnapshotAsync(DurableOperationRecord operation, CancellationToken cancellationToken)
    {
        var lastEventId = await store.GetLastEventIdAsync(operation.Id, cancellationToken);
        var prefix = options.Value.RoutePrefix.TrimEnd('/');
        var root = $"{prefix}/{operation.Id}";
        return new DurableOperationSnapshot
        {
            Id = operation.Id, OperationType = operation.OperationType, OperationVersion = operation.OperationVersion,
            Status = operation.Status, Progress = operation.Progress, StatusMessage = operation.StatusMessage,
            LastEventId = lastEventId, Attempt = operation.Attempt, CreatedAtUtc = operation.CreatedAtUtc,
            StartedAtUtc = operation.StartedAtUtc, CompletedAtUtc = operation.CompletedAtUtc,
            FailureCode = operation.FailureCode, FailureMessage = operation.FailureMessage,
            PreviousOperationId = operation.PreviousOperationId,
            Links = new(root, $"{root}/events", $"{root}/stream", $"{root}/cancel", $"{root}/result", $"{root}/retry")
        };
    }

    private static string? GetClaim(ClaimsPrincipal user, string claimType)
        => user.FindFirst(claimType)?.Value
            ?? (claimType == ClaimTypes.NameIdentifier ? user.FindFirst("sub")?.Value : null);
}
