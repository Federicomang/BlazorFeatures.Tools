using BlazorFeatures.Tools.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace BlazorFeatures.Tools.Operations.EntityFrameworkCore;

public sealed class DurableOperationEntity
{
    public Guid Id { get; set; }
    public required string OperationType { get; set; }
    public int OperationVersion { get; set; }
    public string? OwnerId { get; set; }
    public string? TenantId { get; set; }
    public DurableOperationStatus Status { get; set; }
    public required string InputJson { get; set; }
    public string? ResultJson { get; set; }
    public decimal? Progress { get; set; }
    public string? StatusMessage { get; set; }
    public string Scheduler { get; set; } = string.Empty;
    public string? SchedulerJobId { get; set; }
    public string Queue { get; set; } = "operations";
    public string? CheckpointJson { get; set; }
    public int Attempt { get; set; }
    public string? IdempotencyKey { get; set; }
    public required string IdempotencyUniqueKey { get; set; }
    public DateTimeOffset? CancellationRequestedAtUtc { get; set; }
    public string? CancellationReason { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? ScheduledAtUtc { get; set; }
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    public DateTimeOffset? LastHeartbeatAtUtc { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureMessage { get; set; }
    public Guid? PreviousOperationId { get; set; }
    public long Version { get; set; }
    public List<DurableOperationEventEntity> Events { get; set; } = [];
}

public sealed class DurableOperationEventEntity
{
    public long Sequence { get; set; }
    public Guid EventId { get; set; }
    public Guid OperationId { get; set; }
    public required string EventType { get; set; }
    public required string PayloadJson { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DurableOperationEntity? Operation { get; set; }
}

public static class DurableOperationModelBuilderExtensions
{
    public static ModelBuilder AddDurableOperations(this ModelBuilder modelBuilder, string? schema = null)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<DurableOperationEntity>(entity => ConfigureOperation(entity, schema));
        modelBuilder.Entity<DurableOperationEventEntity>(entity => ConfigureEvent(entity, schema));
        return modelBuilder;
    }

    private static void ConfigureOperation(EntityTypeBuilder<DurableOperationEntity> entity, string? schema)
    {
        entity.ToTable("DurableOperations", schema);
        entity.HasKey(value => value.Id);
        entity.Property(value => value.OperationType).HasMaxLength(200);
        entity.Property(value => value.OwnerId).HasMaxLength(450);
        entity.Property(value => value.TenantId).HasMaxLength(450);
        entity.Property(value => value.Scheduler).HasMaxLength(100);
        entity.Property(value => value.SchedulerJobId).HasMaxLength(200);
        entity.Property(value => value.Queue).HasMaxLength(100);
        entity.Property(value => value.IdempotencyKey).HasMaxLength(450);
        entity.Property(value => value.FailureCode).HasMaxLength(200);
        entity.Property(value => value.Version).IsConcurrencyToken();
        entity.HasIndex(value => new { value.OwnerId, value.TenantId, value.Status, value.CreatedAtUtc });
        entity.Property(value => value.IdempotencyUniqueKey).HasMaxLength(64);
        entity.HasIndex(value => value.IdempotencyUniqueKey).IsUnique();
    }

    private static void ConfigureEvent(EntityTypeBuilder<DurableOperationEventEntity> entity, string? schema)
    {
        entity.ToTable("DurableOperationEvents", schema);
        entity.HasKey(value => value.Sequence);
        entity.Property(value => value.Sequence).ValueGeneratedOnAdd();
        entity.Property(value => value.EventType).HasMaxLength(200);
        entity.HasIndex(value => value.EventId).IsUnique();
        entity.HasIndex(value => new { value.OperationId, value.Sequence });
        entity.HasOne(value => value.Operation)
            .WithMany(value => value.Events)
            .HasForeignKey(value => value.OperationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
