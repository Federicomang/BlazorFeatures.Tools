using BlazorFeatures.Base.Extensions;
using BlazorFeatures.Base.Server.Extensions;
using BlazorFeatures.Tools.Operations;
using BlazorFeatures.Tools.Operations.EntityFrameworkCore;
using BlazorFeatures.Tools.Server.Operations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Xunit;

namespace BlazorFeatures.Tools.Tests;

public class EntityFrameworkOperationStoreTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Feature_registration_uses_default_or_overridden_context(bool useOverride)
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<TestOperationDbContext>(
            options => options.UseSqlite("Data Source=:memory:"), ServiceLifetime.Scoped);
        services.AddFeatures(features =>
        {
            features.AddAssemblyContaining<EntityFrameworkDurableOperationStartupOptions>();
            if (!useOverride)
                features.SetDefaultDb<TestOperationDbContext>("Data Source=:memory:");

            features.OptionsConfigurator = options =>
            {
                if (options is not EntityFrameworkDurableOperationStartupOptions store)
                    return;

                store.Enabled = true;
                if (useOverride)
                    store.DbContextType = typeof(TestOperationDbContext);
            };
        });

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        using var scope = provider.CreateScope();
        Assert.IsType<EntityFrameworkDurableOperationStore<TestOperationDbContext>>(
            scope.ServiceProvider.GetRequiredService<IDurableOperationStore>());
    }

    [Fact]
    public async Task Store_persists_operations_and_ordered_events()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(cancellationToken);
        var options = new DbContextOptionsBuilder<TestOperationDbContext>().UseSqlite(connection).Options;
        var factory = new TestDbContextFactory(options);
        await using (var context = await factory.CreateDbContextAsync(cancellationToken))
            await context.Database.EnsureCreatedAsync(cancellationToken);
        var store = new EntityFrameworkDurableOperationStore<TestOperationDbContext>(factory);
        var operation = new DurableOperationRecord
        {
            Id = Guid.NewGuid(),
            OperationType = "test.db",
            OperationVersion = 1,
            OwnerId = "user-1",
            Status = DurableOperationStatus.Pending,
            InputJson = "{}",
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        await store.CreateAsync(operation, cancellationToken);
        Assert.True(await store.MarkScheduledAsync(operation.Id, "test", "job-1", DateTimeOffset.UtcNow, cancellationToken));
        Assert.True(await store.TryStartAsync(operation.Id, DateTimeOffset.UtcNow, cancellationToken));
        var appended = await store.AppendEventsAsync(operation.Id,
        [
            new(Guid.NewGuid(), "first", JsonSerializer.SerializeToElement(new { value = 1 }), DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), "second", JsonSerializer.SerializeToElement(new { value = 2 }), DateTimeOffset.UtcNow)
        ], cancellationToken);

        var loaded = await store.GetAsync(operation.Id, cancellationToken);
        var page = await store.ReadEventsAsync(operation.Id, 0, 10, cancellationToken);
        Assert.Equal(DurableOperationStatus.Running, loaded?.Status);
        Assert.Equal(2, appended.Count);
        Assert.Equal(["first", "second"], page.Items.Select(value => value.EventType));
        Assert.True(page.Items[0].Id < page.Items[1].Id);
    }

    private sealed class TestOperationDbContext(DbContextOptions<TestOperationDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddDurableOperations();
    }

    private sealed class TestDbContextFactory(DbContextOptions<TestOperationDbContext> options) : IDbContextFactory<TestOperationDbContext>
    {
        public TestOperationDbContext CreateDbContext() => new(options);
        public Task<TestOperationDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }
}
