using BlazorFeatures.Tools.Hangfire;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BlazorFeatures.Tools.Tests;

public class HangfireContextTests
{
    [Fact]
    public void Registration_is_idempotent_and_uses_one_context_instance()
    {
        var services = new ServiceCollection();

        services.AddBlazorFeaturesHangfire();
        services.AddBlazorFeaturesHangfire();

        using var provider = services.BuildServiceProvider();
        var neutralContext = provider.GetRequiredService<IBackgroundJobContext>();
        var nativeContext = provider.GetRequiredService<IHangfireNativeJobContext>();

        Assert.Same(neutralContext, nativeContext);
        Assert.False(neutralContext.IsJobExecution);
    }

    [Fact]
    public void Ambient_snapshot_is_cleared_after_execution()
    {
        var context = new HangfireJobContext();
        var snapshot = new BackgroundJobExecutionSnapshot(
            "job-42",
            "operations",
            2,
            "correlation-7",
            DateTimeOffset.UtcNow);

        HangfireJobContext.Set(snapshot, null);

        Assert.True(context.IsJobExecution);
        Assert.Equal("job-42", context.JobId);
        Assert.Equal("operations", context.Queue);
        Assert.Equal(2, context.RetryAttempt);
        Assert.Equal("correlation-7", context.CorrelationId);

        HangfireJobContext.Clear();

        Assert.False(context.IsJobExecution);
        Assert.Null(context.Current);
    }
}
