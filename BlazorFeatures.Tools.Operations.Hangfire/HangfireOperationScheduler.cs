using BlazorFeatures.Tools.Server.Operations;
using BlazorFeatures.Tools.Hangfire;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BlazorFeatures.Tools.Operations.Hangfire;

public sealed class HangfireOperationScheduler(IBackgroundJobClient jobs) : IOperationScheduler
{
    public string Name => "hangfire";

    public Task<string> ScheduleAsync(Guid operationId, string queue, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(queue);
        var job = Job.FromExpression<HangfireOperationJob>(runner =>
            runner.ExecuteAsync(operationId, CancellationToken.None));
        var jobId = jobs.Create(job, new EnqueuedState(queue));
        return Task.FromResult(jobId);
    }

    public Task RequestCancellationAsync(string schedulerJobId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        jobs.ChangeState(schedulerJobId, new DeletedState(), null);
        return Task.CompletedTask;
    }
}

public sealed class HangfireOperationJob(IOperationRunner runner)
{
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Fail)]
    public Task ExecuteAsync(Guid operationId, CancellationToken cancellationToken)
        => runner.RunAsync(operationId, cancellationToken);
}

public static class HangfireDurableOperationServiceCollectionExtensions
{
    public static IServiceCollection AddHangfireDurableOperations(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddBlazorFeaturesHangfire();
        services.TryAddSingleton<HangfireOperationScheduler>();
        services.Replace(ServiceDescriptor.Singleton<IOperationScheduler>(provider =>
            provider.GetRequiredService<HangfireOperationScheduler>()));
        services.AddTransient<HangfireOperationJob>();
        return services;
    }
}
