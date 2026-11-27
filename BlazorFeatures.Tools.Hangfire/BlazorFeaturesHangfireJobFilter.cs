using System.Diagnostics;
using CreatingContext = global::Hangfire.Client.CreatingContext;
using CreatedContext = global::Hangfire.Client.CreatedContext;
using IClientFilter = global::Hangfire.Client.IClientFilter;
using EnqueuedState = global::Hangfire.States.EnqueuedState;
using IServerFilter = global::Hangfire.Server.IServerFilter;
using PerformedContext = global::Hangfire.Server.PerformedContext;
using PerformingContext = global::Hangfire.Server.PerformingContext;

namespace BlazorFeatures.Tools.Hangfire;

public sealed class BlazorFeaturesHangfireJobFilter : IClientFilter, IServerFilter
{
    internal const string CorrelationIdParameter = "BlazorFeatures.CorrelationId";
    internal const string QueueParameter = "BlazorFeatures.Queue";
    internal const string RetryCountParameter = "RetryCount";

    public void OnCreating(CreatingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.InitialState is EnqueuedState enqueuedState)
            context.SetJobParameter(QueueParameter, enqueuedState.Queue);

        var correlationId = Activity.Current?.TraceId.ToString();
        if (!string.IsNullOrWhiteSpace(correlationId))
            context.SetJobParameter(CorrelationIdParameter, correlationId);
    }

    public void OnCreated(CreatedContext context)
    {
    }

    public void OnPerforming(PerformingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        HangfireJobContext.Set(
            new BackgroundJobExecutionSnapshot(
                context.BackgroundJob.Id,
                context.GetJobParameter<string?>(QueueParameter),
                context.GetJobParameter<int?>(RetryCountParameter),
                context.GetJobParameter<string?>(CorrelationIdParameter),
                DateTimeOffset.UtcNow),
            context);
    }

    public void OnPerformed(PerformedContext context)
    {
        HangfireJobContext.Clear();
    }
}
