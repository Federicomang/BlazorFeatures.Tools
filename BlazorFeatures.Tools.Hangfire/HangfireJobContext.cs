using PerformingContext = global::Hangfire.Server.PerformingContext;

namespace BlazorFeatures.Tools.Hangfire;

public interface IHangfireNativeJobContext
{
    PerformingContext? NativeContext { get; }
}

public sealed class HangfireJobContext : IBackgroundJobContext, IHangfireNativeJobContext
{
    private static readonly AsyncLocal<ContextHolder?> AmbientContext = new();

    public BackgroundJobExecutionSnapshot? Current => AmbientContext.Value?.Snapshot;

    public PerformingContext? NativeContext => AmbientContext.Value?.NativeContext;

    public bool IsJobExecution => Current != null;

    public string? JobId => Current?.JobId;

    public string? Queue => Current?.Queue;

    public int? RetryAttempt => Current?.RetryAttempt;

    public string? CorrelationId => Current?.CorrelationId;

    public DateTimeOffset? StartedAtUtc => Current?.StartedAtUtc;

    internal static void Set(
        BackgroundJobExecutionSnapshot snapshot,
        PerformingContext? nativeContext)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        Clear();
        AmbientContext.Value = new ContextHolder(snapshot, nativeContext);
    }

    internal static void Clear()
    {
        var holder = AmbientContext.Value;
        if (holder != null)
        {
            holder.Snapshot = null;
            holder.NativeContext = null;
        }

        AmbientContext.Value = null;
    }

    private sealed class ContextHolder(
        BackgroundJobExecutionSnapshot snapshot,
        PerformingContext? nativeContext)
    {
        internal BackgroundJobExecutionSnapshot? Snapshot { get; set; } = snapshot;

        internal PerformingContext? NativeContext { get; set; } = nativeContext;
    }
}
