namespace BlazorFeatures.Tools.Hangfire;

public sealed record BackgroundJobExecutionSnapshot(
    string JobId,
    string? Queue,
    int? RetryAttempt,
    string? CorrelationId,
    DateTimeOffset StartedAtUtc);

public interface IBackgroundJobContext
{
    BackgroundJobExecutionSnapshot? Current { get; }

    bool IsJobExecution { get; }

    string? JobId { get; }

    string? Queue { get; }

    int? RetryAttempt { get; }

    string? CorrelationId { get; }

    DateTimeOffset? StartedAtUtc { get; }
}
