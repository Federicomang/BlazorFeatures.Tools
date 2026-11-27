using BlazorFeatures.Tools.Operations;
using BlazorFeatures.Tools.Server.Operations;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;
using System.Text.Json;
using Xunit;

namespace BlazorFeatures.Tools.Tests;

public class DurableOperationTests
{
    [Fact]
    public async Task Operation_runs_to_completion_and_persists_replayable_events()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateServices<CompletingHandler>();
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IDurableOperationService>();
        var operation = await service.StartAsync("test.complete", JsonSerializer.SerializeToElement(new TestInput(21)), "request-1", User, cancellationToken);

        await scope.ServiceProvider.GetRequiredService<IOperationRunner>().RunAsync(operation.Id, cancellationToken);

        var completed = await service.GetAsync(operation.Id, User, cancellationToken);
        Assert.NotNull(completed);
        Assert.Equal(DurableOperationStatus.Succeeded, completed.Status);
        Assert.Equal(100, completed.Progress);
        var events = await service.GetEventsAsync(operation.Id, 0, 100, User, cancellationToken);
        Assert.NotNull(events);
        Assert.Contains(events.Items, value => value.EventType == DurableOperationEventTypes.Started);
        Assert.Contains(events.Items, value => value.EventType == DurableOperationEventTypes.Progress);
        Assert.Contains(events.Items, value => value.EventType == "test.value");
        Assert.Contains(events.Items, value => value.EventType == DurableOperationEventTypes.Succeeded);
        Assert.Equal(events.Items.OrderBy(value => value.Id).Select(value => value.Id), events.Items.Select(value => value.Id));
        var result = await service.GetResultAsync(operation.Id, User, cancellationToken);
        Assert.Equal(42, result?.Value.EnumerateObject().Single().Value.GetInt32());
        var stored = await provider.GetRequiredService<IDurableOperationStore>().GetAsync(operation.Id, cancellationToken);
        Assert.Equal(21, JsonSerializer.Deserialize<TestCheckpoint>(stored!.CheckpointJson!)?.LastValue);
    }

    [Fact]
    public async Task Idempotency_key_returns_the_existing_operation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateServices<CompletingHandler>();
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IDurableOperationService>();

        var first = await service.StartAsync("test.complete", JsonSerializer.SerializeToElement(new TestInput(1)), "same-key", User, cancellationToken);
        var second = await service.StartAsync("test.complete", JsonSerializer.SerializeToElement(new TestInput(999)), "same-key", User, cancellationToken);

        Assert.Equal(first.Id, second.Id);
        Assert.Single(((FakeScheduler)provider.GetRequiredService<IOperationScheduler>()).Scheduled);
    }

    [Fact]
    public async Task Running_operation_observes_durable_cancellation_request()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var provider = CreateServices<CancellableHandler>(options =>
            options.RunnerHeartbeatInterval = TimeSpan.FromMilliseconds(10));
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IDurableOperationService>();
        var control = provider.GetRequiredService<CancellationControl>();
        var operation = await service.StartAsync("test.cancel", JsonSerializer.SerializeToElement(new TestInput(1)), null, User, cancellationToken);
        var run = scope.ServiceProvider.GetRequiredService<IOperationRunner>().RunAsync(operation.Id, cancellationToken);
        await control.Started.Task;

        var cancelling = await service.CancelAsync(operation.Id, "user request", User, cancellationToken);
        await run;

        Assert.Equal(DurableOperationStatus.CancellationRequested, cancelling?.Status);
        var cancelled = await service.GetAsync(operation.Id, User, cancellationToken);
        Assert.Equal(DurableOperationStatus.Cancelled, cancelled?.Status);
        var events = await service.GetEventsAsync(operation.Id, 0, 100, User, cancellationToken);
        Assert.Contains(events!.Items, value => value.EventType == DurableOperationEventTypes.CancellationRequested);
        Assert.Contains(events.Items, value => value.EventType == DurableOperationEventTypes.Cancelled);
    }

    private static ServiceProvider CreateServices<THandler>(Action<DurableOperationServerOptions>? configure = null)
        where THandler : class, IDurableOperationHandler<TestInput, TestResult>
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<CancellationControl>();
        services.AddDurableOperations(configure);
        services.AddSingleton<IOperationScheduler, FakeScheduler>();
        var operationType = typeof(THandler) == typeof(CancellableHandler) ? "test.cancel" : "test.complete";
        services.AddDurableOperation<THandler, TestInput, TestResult>(operationType);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private static ClaimsPrincipal User { get; } = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "user-1")], "test"));

    public sealed record TestInput(int Value);
    public sealed record TestResult(int Value);
    public sealed record TestCheckpoint(int LastValue);

    public sealed class CompletingHandler : IDurableOperationHandler<TestInput, TestResult>
    {
        public async Task<TestResult> ExecuteAsync(TestInput input, IDurableOperationContext context, CancellationToken cancellationToken)
        {
            await context.ReportProgressAsync(50, "half", cancellationToken);
            await context.PublishAsync("test.value", new { input.Value }, cancellationToken);
            await context.PublishAndSaveCheckpointAsync("test.checkpoint", new { input.Value }, new TestCheckpoint(input.Value), cancellationToken);
            return new(input.Value * 2);
        }
    }

    public sealed class CancellableHandler(CancellationControl control) : IDurableOperationHandler<TestInput, TestResult>
    {
        public async Task<TestResult> ExecuteAsync(TestInput input, IDurableOperationContext context, CancellationToken cancellationToken)
        {
            control.Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new(input.Value);
        }
    }

    public sealed class CancellationControl
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class FakeScheduler : IOperationScheduler
    {
        public string Name => "fake";
        public List<Guid> Scheduled { get; } = [];

        public Task<string> ScheduleAsync(Guid operationId, string queue, CancellationToken cancellationToken = default)
        {
            Scheduled.Add(operationId);
            return Task.FromResult($"job-{operationId:N}");
        }

        public Task RequestCancellationAsync(string schedulerJobId, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
