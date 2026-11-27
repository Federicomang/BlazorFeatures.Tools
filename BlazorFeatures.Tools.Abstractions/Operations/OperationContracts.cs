using System.Text.Json;

namespace BlazorFeatures.Tools.Operations;

public enum DurableOperationStatus
{
    Pending,
    Scheduled,
    Running,
    CancellationRequested,
    Cancelled,
    Succeeded,
    Failed
}

public static class DurableOperationStatusExtensions
{
    public static bool IsTerminal(this DurableOperationStatus status)
        => status is DurableOperationStatus.Cancelled
            or DurableOperationStatus.Succeeded
            or DurableOperationStatus.Failed;

    public static bool IsActive(this DurableOperationStatus status)
        => !status.IsTerminal();
}

public sealed record StartOperationRequest
{
    public required JsonElement Input { get; init; }

    public string? IdempotencyKey { get; init; }
}

public sealed record CancelOperationRequest
{
    public string? Reason { get; init; }
}

public sealed record DurableOperationSnapshot
{
    public required Guid Id { get; init; }

    public required string OperationType { get; init; }

    public required int OperationVersion { get; init; }

    public required DurableOperationStatus Status { get; init; }

    public decimal? Progress { get; init; }

    public string? StatusMessage { get; init; }

    public long? LastEventId { get; init; }

    public int Attempt { get; init; }

    public DateTimeOffset CreatedAtUtc { get; init; }

    public DateTimeOffset? StartedAtUtc { get; init; }

    public DateTimeOffset? CompletedAtUtc { get; init; }

    public string? FailureCode { get; init; }

    public string? FailureMessage { get; init; }

    public Guid? PreviousOperationId { get; init; }

    public required OperationLinks Links { get; init; }
}

public sealed record OperationLinks(
    string Status,
    string Events,
    string Stream,
    string Cancel,
    string Result,
    string Retry);

public sealed record DurableOperationEvent
{
    public required long Id { get; init; }

    public required Guid EventId { get; init; }

    public required Guid OperationId { get; init; }

    public required string EventType { get; init; }

    public required JsonElement Data { get; init; }

    public DateTimeOffset CreatedAtUtc { get; init; }
}

public sealed record DurableOperationEventPage
{
    public required IReadOnlyList<DurableOperationEvent> Items { get; init; }

    public long? LastEventId { get; init; }

    public bool HasMore { get; init; }
}

public sealed record DurableOperationResult
{
    public required Guid OperationId { get; init; }

    public required JsonElement Value { get; init; }
}

public sealed record OperationListPage
{
    public required IReadOnlyList<DurableOperationSnapshot> Items { get; init; }

    public string? NextCursor { get; init; }
}

public static class DurableOperationEventTypes
{
    public const string Scheduled = "operation.scheduled";
    public const string Started = "operation.started";
    public const string Progress = "operation.progress";
    public const string CancellationRequested = "operation.cancellation-requested";
    public const string Cancelled = "operation.cancelled";
    public const string Succeeded = "operation.succeeded";
    public const string Failed = "operation.failed";
}

public static class DurableOperationProtocol
{
    public const string DefaultRoutePrefix = "/api/operations";
    public const string LastEventIdHeader = "Last-Event-ID";
    public const string IdempotencyKeyHeader = "Idempotency-Key";
}
